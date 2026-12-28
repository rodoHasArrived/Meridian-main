import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { act, renderHook, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { axe } from "jest-axe";
import { useNavigate } from "react-router-dom";

import { OrderRecoveryProvider } from "@/hooks/order-recovery";
import { useOrderTicketViewModel } from "./trading-screen.view-model";
import { ApiError } from "@/lib/api-errors";
import { computeIntradayMetrics, LiveQuotesScreen } from "@/screens/live-quotes-screen";
import { liveQuoteTradeId, tradeQuantityUnit } from "@/screens/live-quotes-screen.trade-evidence";
import {
  LIVE_QUOTES_EMPTY_VALUE,
  buildLiveMarketDataWorkspaceViewModel,
  buildLiveQuoteRefreshCommand,
  buildLiveQuoteSymbolLookupViewModel,
  buildLiveQuotesSessionStatsViewModel,
  buildLiveQuotesMarketViewModel,
  buildOrderRequest,
  buildPriceSparklineViewModel,
  buildQuickTradeTicketViewModel,
  formatMarketPrice,
  formatMarketSize,
  formatMarketTime,
  initialQuickTicketState,
  normalizeLiveQuoteSymbols,
  useQuickTradeTicket,
  validateQuickTicket
} from "@/screens/live-quotes-screen.view-model";
import { renderWithRouter, waitForAsyncEffects } from "@/test/render";
import * as api from "@/lib/api";
import * as executionApi from "@/lib/api/execution-workflows.api";
import type { ServerOrderPreview } from "@/lib/api/execution-workflows.api";
import type { OrderResult } from "@/types";
import { formatTicketPrice } from "./live-quotes-screen.quick-trade";

const quoteFixture = {
  symbol: "AAPL",
  quote: {
    symbol: "AAPL",
    timestamp: "2026-05-08T15:00:00.000Z",
    bidPrice: 188.05,
    bidSize: 200,
    askPrice: 188.07,
    askSize: 150,
    midPrice: 188.06,
    spread: 0.02,
    sequenceNumber: 42,
    streamId: "stream-1",
    venue: "NASDAQ",
    session: {
      sessionDate: "2026-05-08",
      open: 187.00,
      high: 188.50,
      low: 186.80,
      last: 188.06,
      volume: 1_250_000,
      vwap: 187.74,
      tradeCount: 4321,
      change: 1.06,
      changePercent: 0.5668,
      firstTradeAt: "2026-05-08T13:30:00.000Z",
      lastTradeAt: "2026-05-08T14:59:59.000Z"
    }
  },
  timestamp: "2026-05-08T15:00:00.000Z"
};

const tradesFixture = {
  symbol: "AAPL",
  trades: [],
  count: 0,
  timestamp: "2026-05-08T15:00:00.000Z"
};

const tradesWithPrintsFixture = {
  ...tradesFixture,
  trades: [
    {
      symbol: "AAPL",
      timestamp: "2026-05-08T15:00:00.000Z",
      price: 188.06,
      size: 75,
      aggressor: "Buy",
      sequenceNumber: 10,
      streamId: "stream-1",
      venue: "NASDAQ"
    }
  ],
  count: 1
};

const tradesWithTwoPrintsFixture = {
  ...tradesFixture,
  trades: [
    {
      symbol: "AAPL",
      timestamp: "2026-05-08T15:00:01.000Z",
      price: 188.08,
      size: 125,
      aggressor: "Sell",
      sequenceNumber: 11,
      streamId: "stream-1",
      venue: "NASDAQ"
    },
    {
      symbol: "AAPL",
      timestamp: "2026-05-08T15:00:00.000Z",
      price: 188.06,
      size: 75,
      aggressor: "Buy",
      sequenceNumber: 10,
      streamId: "stream-1",
      venue: "NASDAQ"
    }
  ],
  count: 2
};

const orderbookFixture = {
  symbol: "AAPL",
  timestamp: "2026-05-08T15:00:00.000Z",
  bids: [{ side: "Bid", level: 1, price: 188.05, size: 200, marketMaker: null }],
  asks: [{ side: "Ask", level: 1, price: 188.07, size: 150, marketMaker: null }],
  midPrice: 188.06,
  imbalance: 0,
  marketState: "Open",
  sequenceNumber: 42,
  isStale: false,
  streamId: "stream-1",
  venue: "NASDAQ"
};

const msftQuoteFixture = {
  ...quoteFixture,
  symbol: "MSFT",
  quote: {
    ...quoteFixture.quote,
    symbol: "MSFT",
    bidPrice: 421.1,
    bidSize: 300,
    askPrice: 421.2,
    askSize: 250,
    midPrice: 421.15,
    spread: 0.1,
    sequenceNumber: 99,
    streamId: "stream-2",
    venue: "NYSE"
  }
};

const msftTradesFixture = {
  ...tradesFixture,
  symbol: "MSFT"
};

const msftOrderbookFixture = {
  ...orderbookFixture,
  symbol: "MSFT",
  bids: [{ side: "Bid", level: 1, price: 421.1, size: 300, marketMaker: null }],
  asks: [{ side: "Ask", level: 1, price: 421.2, size: 250, marketMaker: null }],
  midPrice: 421.15,
  spread: 0.1,
  sequenceNumber: 99,
  streamId: "stream-2",
  venue: "NYSE"
};

const FUND_ACCOUNT_ID = "11111111-2222-3333-4444-555555555555";

function serverPreview(overrides: Partial<ServerOrderPreview> = {}): ServerOrderPreview {
  return {
    fingerprint: "fp-1",
    evaluatedAt: "2026-05-08T15:00:00Z",
    expiresAt: "2999-01-01T00:00:00Z",
    canSubmit: true,
    requiresApproval: false,
    impact: { fundAccountId: FUND_ACCOUNT_ID, symbol: "AAPL", side: "Buy", orderType: "Limit", executionMode: "Paper",
      quantity: "10", currency: "USD", estimatedNotional: "1880.50", revision: "review-v1" },
    estimatedNotional: 18807,
    estimatedFees: 1.25,
    reference: { price: 188.07, observedAt: "2026-05-08T15:00:00Z", source: "Alpaca" },
    checks: [{ code: "risk", status: "Passed", message: "Within limits." }],
    ...overrides
  };
}

const submittedUnderPreview = { fundAccountId: FUND_ACCOUNT_ID, sessionIntent: "RegularOnly", clientOrderId: expect.stringMatching(/^meridian-/) };
const submittedWithReason = { ...submittedUnderPreview, previewRevision: "review-v1", metadata: { operatorRationale: "desk rebalance" } };

function deferred<T>() {
  let resolve!: (value: T) => void;
  let reject!: (reason?: unknown) => void;
  const promise = new Promise<T>((promiseResolve, promiseReject) => {
    resolve = promiseResolve;
    reject = promiseReject;
  });

  return { promise, resolve, reject };
}

describe("computeIntradayMetrics", () => {
  const trade = (overrides: Partial<{ price: number; size: number; timestamp: string; sequenceNumber: number }> = {}) => ({
    symbol: "AAPL",
    timestamp: overrides.timestamp ?? "2026-05-08T15:00:00.000Z",
    price: overrides.price ?? 100,
    size: overrides.size ?? 10,
    aggressor: "Buy",
    sequenceNumber: overrides.sequenceNumber ?? 1,
    streamId: null,
    venue: null
  });

  it("uses the provider quantity for both volume and VWAP, including a sub-share print", () => {
    const metrics = computeIntradayMetrics([
      { ...trade({ price: 30, size: 1 }), exactSize: 1.25 },
      { ...trade({ price: 20, size: 0 }), exactSize: 0.5 }
    ]);
    expect(metrics.volume).toBe(1.75);
    expect(metrics.vwap).toBeCloseTo(47.5 / 1.75);
    expect(formatMarketSize(0.000001)).toBe("0.000001");
    const combined = computeIntradayMetrics([0.1, 0.2].map((exactSize) => ({ ...trade({ size: 0 }), exactSize })));
    expect(formatMarketSize(combined.volume)).toBe("0.3");
  });

  it("returns empty metrics when no trades", () => {
    const metrics = computeIntradayMetrics([]);
    expect(metrics.count).toBe(0);
    expect(metrics.last).toBeNull();
    expect(metrics.change).toBeNull();
    expect(metrics.series).toEqual([]);
  });

  it("computes open/high/low/last/vwap from chronological order (API returns newest first)", () => {
    // API returns most-recent first
    const trades = [
      trade({ price: 110, size: 10, timestamp: "2026-05-08T15:02:00.000Z", sequenceNumber: 3 }),
      trade({ price: 95,  size: 20, timestamp: "2026-05-08T15:01:00.000Z", sequenceNumber: 2 }),
      trade({ price: 100, size: 10, timestamp: "2026-05-08T15:00:00.000Z", sequenceNumber: 1 })
    ];
    const metrics = computeIntradayMetrics(trades);
    expect(metrics.count).toBe(3);
    expect(metrics.open).toBe(100);
    expect(metrics.last).toBe(110);
    expect(metrics.high).toBe(110);
    expect(metrics.low).toBe(95);
    expect(metrics.volume).toBe(40);
    // VWAP: (100*10 + 95*20 + 110*10) / 40 = (1000 + 1900 + 1100) / 40 = 4000/40 = 100
    expect(metrics.vwap).toBe(100);
    expect(metrics.change).toBe(10);
    expect(metrics.changePct).toBeCloseTo(10, 5);
    expect(metrics.series.map((p) => p.price)).toEqual([100, 95, 110]);
  });

  it("ignores invalid prices but keeps valid ones", () => {
    const trades = [
      trade({ price: 105, size: 5, timestamp: "2026-05-08T15:01:00.000Z", sequenceNumber: 2 }),
      trade({ price: 0, size: 5, timestamp: "2026-05-08T15:00:30.000Z", sequenceNumber: 1 }),
      trade({ price: 100, size: 5, timestamp: "2026-05-08T15:00:00.000Z", sequenceNumber: 0 })
    ];
    const metrics = computeIntradayMetrics(trades);
    expect(metrics.count).toBe(3); // count is total trades
    expect(metrics.series).toHaveLength(2); // but invalid prices excluded from chart
    expect(metrics.high).toBe(105);
    expect(metrics.low).toBe(100);
  });
});

describe("validateQuickTicket", () => {
  it("rejects empty quantity", () => {
    expect(validateQuickTicket({ side: "Buy", type: "Limit", quantity: "", limitPrice: "10" })).toMatch(/quantity/i);
  });

  it("rejects zero or negative quantity", () => {
    expect(validateQuickTicket({ side: "Buy", type: "Limit", quantity: "0", limitPrice: "10" })).toMatch(/quantity/i);
    expect(validateQuickTicket({ side: "Buy", type: "Limit", quantity: "-5", limitPrice: "10" })).toMatch(/quantity/i);
  });

  it("rejects fractional quantity", () => {
    expect(validateQuickTicket({ side: "Buy", type: "Limit", quantity: "1.5", limitPrice: "10" })).toMatch(/whole/i);
  });

  it("requires limit price for limit orders", () => {
    expect(validateQuickTicket({ side: "Buy", type: "Limit", quantity: "10", limitPrice: "" })).toMatch(/limit/i);
    expect(validateQuickTicket({ side: "Buy", type: "Limit", quantity: "10", limitPrice: "0" })).toMatch(/limit/i);
  });

  it("rejects exponent, hex, and signed numeric text instead of coercing it", () => {
    for (const malformed of ["1e3", "0x10", "+5", "1,000", "Infinity"]) {
      expect(validateQuickTicket({ side: "Buy", type: "Limit", quantity: malformed, limitPrice: "10" })).toBe(
        "Enter a quantity greater than zero."
      );
      expect(validateQuickTicket({ side: "Buy", type: "Limit", quantity: "10", limitPrice: malformed })).toBe(
        "Enter a limit price greater than zero."
      );
    }
  });

  it("does not require limit price for market orders", () => {
    expect(validateQuickTicket({ side: "Buy", type: "Market", quantity: "10", limitPrice: "" })).toBeNull();
  });

  it("accepts a valid limit ticket", () => {
    expect(validateQuickTicket({ side: "Sell", type: "Limit", quantity: "10", limitPrice: "188.05" })).toBeNull();
  });

  it("builds market and limit order requests from ticket state", () => {
    expect(buildOrderRequest("AAPL", { side: "Buy", type: "Market", quantity: "5", limitPrice: "" })).toEqual({
      symbol: "AAPL",
      side: "Buy",
      type: "Market",
      quantity: "5"
    });
    expect(buildOrderRequest("AAPL", { side: "Sell", type: "Limit", quantity: "10", limitPrice: "188.05" })).toEqual({
      symbol: "AAPL",
      side: "Sell",
      type: "Limit",
      quantity: "10",
      limitPrice: "188.05"
    });
  });

  it("keeps quick-ticket form fields and accessible copy in the view model", () => {
    const vm = buildQuickTradeTicketViewModel({
      activeSymbol: "AAPL",
      ticket: { side: "Buy", type: "Limit", quantity: "", limitPrice: "", phase: "idle", message: null, details: [], orderId: null, acknowledged: false },
      seedTicket: vi.fn(),
      updateField: vi.fn(),
      setReviewAcknowledged: vi.fn(),
      submitTicket: vi.fn(),
      resetTicket: vi.fn()
    });

    expect(vm.formLabel).toBe("Quick trade ticket for AAPL");
    expect(vm.quantityInvalid).toBe(false);
    expect(vm.priceInvalid).toBe(false);
    expect(vm.submitCommand).toMatchObject({
      disabled: true,
      disabledReason: "Enter a quantity greater than zero."
    });
    expect(vm.status).toMatchObject({
      role: "status",
      tone: "default",
      message: "Enter a quantity to enable order submission.",
      showErrorIcon: false,
      actions: []
    });
    expect(vm.fields.quantity).toMatchObject({
      id: "quick-ticket-quantity",
      label: "Quantity",
      ariaLabel: "Order quantity in shares",
      placeholder: "100",
      describedBy: vm.status.id,
      inputMode: "numeric",
      min: 1,
      step: 1
    });
    expect(vm.fields.limitPrice).toMatchObject({
      id: "quick-ticket-price",
      label: "Limit price",
      ariaLabel: "Limit price",
      placeholder: "0.00",
      describedBy: vm.status.id,
      inputMode: "decimal",
      min: 0,
      step: "any"
    });
    expect(vm.reviewAcknowledgement).toMatchObject({
      checked: false,
      disabled: true,
      disabledReason: "Enter a quantity greater than zero."
    });
  });

  it("requires quick-ticket review acknowledgement after fields are valid", () => {
    const vm = buildQuickTradeTicketViewModel({
      activeSymbol: "AAPL",
      ticket: { side: "Buy", type: "Limit", quantity: "10", limitPrice: "188.05", phase: "idle", message: null, details: [], orderId: null, acknowledged: false },
      seedTicket: vi.fn(),
      updateField: vi.fn(),
      setReviewAcknowledged: vi.fn(),
      submitTicket: vi.fn(),
      resetTicket: vi.fn()
    });

    expect(vm.reviewAcknowledgement).toMatchObject({
      label: "I reviewed this order ticket",
      description: "Buy 10 AAPL as a limit order at 188.05.",
      checked: false,
      disabled: false,
      disabledReason: null
    });
    expect(vm.submitCommand).toMatchObject({
      disabled: true,
      disabledReason: "Review and acknowledge the ticket before submitting."
    });
    expect(vm.status).toMatchObject({
      role: "status",
      message: "Review side, quantity, and price, then acknowledge before submitting."
    });

    const acknowledged = buildQuickTradeTicketViewModel({
      activeSymbol: "AAPL",
      ticket: { side: "Buy", type: "Limit", quantity: "10", limitPrice: "188.05", phase: "idle", message: null, details: [], orderId: null, acknowledged: true },
      seedTicket: vi.fn(),
      updateField: vi.fn(),
      setReviewAcknowledged: vi.fn(),
      submitTicket: vi.fn(),
      resetTicket: vi.fn()
    });

    expect(acknowledged.submitCommand).toMatchObject({
      disabled: false,
      disabledReason: null
    });
    expect(acknowledged.status.message).toBe("Orders route through Meridian's pre-trade risk and execution controls.");
    expect(acknowledged.status.actions).toEqual([]);
  });

  it("keeps seeded ticket confirmation in the quick-ticket view model", () => {
    const vm = buildQuickTradeTicketViewModel({
      activeSymbol: "AAPL",
      ticket: {
        side: "Sell",
        type: "Limit",
        quantity: "",
        limitPrice: "188.05",
        phase: "seeded",
        message: "Seeded sell AAPL limit ticket at 188.05. Enter quantity, then acknowledge before submitting.",
        details: [],
        orderId: null,
        acknowledged: false
      },
      seedTicket: vi.fn(),
      updateField: vi.fn(),
      setReviewAcknowledged: vi.fn(),
      submitTicket: vi.fn(),
      resetTicket: vi.fn()
    });

    expect(vm.status).toMatchObject({
      role: "status",
      tone: "success",
      message: "Seeded sell AAPL limit ticket at 188.05. Enter quantity, then acknowledge before submitting.",
      showSuccessIcon: true,
      actions: []
    });
    expect(vm.submitCommand.disabledReason).toBe("Enter a quantity greater than zero.");
  });

  it("surfaces Trading readiness handoffs after accepted and rejected submissions", () => {
    const accepted = buildQuickTradeTicketViewModel({
      activeSymbol: "AAPL",
      ticket: {
        side: "Buy",
        type: "Limit",
        quantity: "10",
        limitPrice: "188.05",
        phase: "submitted",
        message: "Order ORD-1 accepted.",
        details: [],
        orderId: "ORD-1",
        acknowledged: false
      },
      seedTicket: vi.fn(),
      updateField: vi.fn(),
      setReviewAcknowledged: vi.fn(),
      submitTicket: vi.fn(),
      resetTicket: vi.fn()
    });

    expect(accepted.status.actions).toEqual([
      {
        id: "trading-readiness",
        label: "Review readiness",
        href: "/trading/readiness",
        ariaLabel: "Open Trading readiness after order ORD-1 was accepted"
      }
    ]);

    const rejected = buildQuickTradeTicketViewModel({
      activeSymbol: "AAPL",
      ticket: {
        side: "Sell",
        type: "Market",
        quantity: "10",
        limitPrice: "",
        phase: "error",
        message: "Insufficient buying power",
        details: ["Meridian service returned 409. Open diagnostics for technical details."],
        orderId: null,
        acknowledged: false
      },
      seedTicket: vi.fn(),
      updateField: vi.fn(),
      setReviewAcknowledged: vi.fn(),
      submitTicket: vi.fn(),
      resetTicket: vi.fn()
    });

    expect(rejected.status.actions).toEqual([
      {
        id: "trading-readiness",
        label: "Review readiness",
        href: "/trading/readiness",
        ariaLabel: "Open Trading readiness after AAPL order submission failed"
      }
    ]);
  });

  it("switches quick-ticket price metadata for market orders", () => {
    const vm = buildQuickTradeTicketViewModel({
      activeSymbol: "AAPL",
      ticket: { side: "Buy", type: "Market", quantity: "10", limitPrice: "", phase: "idle", message: null, details: [], orderId: null, acknowledged: false },
      seedTicket: vi.fn(),
      updateField: vi.fn(),
      setReviewAcknowledged: vi.fn(),
      submitTicket: vi.fn(),
      resetTicket: vi.fn()
    });

    expect(vm.fields.limitPrice).toMatchObject({
      label: "Price (market)",
      ariaLabel: "Market order price",
      placeholder: "Best available",
      disabled: true,
      disabledReason: "Market orders route at the best available price."
    });
    expect(vm.priceDisabled).toBe(true);
  });

  it("locks quick-ticket fields while an order is submitting", () => {
    const vm = buildQuickTradeTicketViewModel({
      activeSymbol: "AAPL",
      ticket: {
        side: "Buy",
        type: "Limit",
        quantity: "10",
        limitPrice: "188.05",
        phase: "submitting",
        message: null,
        details: [],
        orderId: null,
        acknowledged: false
      },
      seedTicket: vi.fn(),
      updateField: vi.fn(),
      setReviewAcknowledged: vi.fn(),
      submitTicket: vi.fn(),
      resetTicket: vi.fn()
    });

    expect(vm.submitting).toBe(true);
    expect(vm.fields.side.disabledReason).toBe("Order submission is in progress; wait before editing the ticket.");
    expect(vm.fields.type.disabled).toBe(true);
    expect(vm.fields.quantity.disabled).toBe(true);
    expect(vm.fields.limitPrice.disabled).toBe(true);
    expect(vm.submitCommand).toMatchObject({
      disabled: true,
      disabledReason: "Order submission is already running.",
      busy: true
    });
  });
});

describe("useQuickTradeTicket", () => {
  it("announces a seeded limit ticket and clears seed feedback when edited", () => {
    const submitOrder = vi.fn();
    const { result } = renderHook(() => useQuickTradeTicket("AAPL", { submitOrder }));

    act(() => {
      result.current.seedTicket("Sell", 188.05);
    });

    expect(result.current.ticket).toMatchObject({
      side: "Sell",
      type: "Limit",
      limitPrice: "188.05",
      phase: "seeded",
      message: "Seeded sell AAPL limit ticket at 188.05. Enter quantity, then acknowledge before submitting.",
      acknowledged: false
    });
    expect(result.current.status.message).toBe(
      "Seeded sell AAPL limit ticket at 188.05. Enter quantity, then acknowledge before submitting."
    );

    act(() => {
      result.current.updateField("quantity", "25");
    });

    expect(result.current.ticket.phase).toBe("idle");
    expect(result.current.ticket.message).toBeNull();
    expect(result.current.status.message).toBe("Review side, quantity, and price, then acknowledge before submitting.");
  });

  it("ignores in-flight submit results after the active symbol changes", async () => {
    const order = deferred<OrderResult>();
    const submitOrder = vi.fn(() => order.promise);
    const quickApi = { submitOrder, previewOrder: vi.fn().mockResolvedValue(serverPreview()) };
    const { result, rerender } = renderHook(
      ({ symbol }: { symbol: string | null }) => useQuickTradeTicket(symbol, quickApi, FUND_ACCOUNT_ID),
      { initialProps: { symbol: "AAPL" } }
    );

    act(() => {
      result.current.updateField("quantity", "10");
      result.current.updateField("limitPrice", "188.05");
    });
    await waitFor(() => expect(result.current.reviewAcknowledgement.disabled).toBe(false));
    act(() => {
      result.current.setRationale("desk rebalance"); result.current.setReviewAcknowledged(true);
    });

    let submitPromise!: Promise<void>;
    act(() => {
      submitPromise = result.current.submitTicket({
        preventDefault: vi.fn()
      } as unknown as Parameters<typeof result.current.submitTicket>[0]);
    });

    await waitFor(() => expect(result.current.ticket.phase).toBe("submitting"));
    expect(submitOrder).toHaveBeenCalledWith({
      symbol: "AAPL",
      side: "Buy",
      type: "Limit",
      quantity: "10",
      limitPrice: "188.05",
      ...submittedWithReason
    });

    rerender({ symbol: "MSFT" });
    await waitFor(() => expect(result.current.ticket.phase).toBe("idle"));

    await act(async () => {
      order.resolve({
        success: true,
        orderId: "ORD-AAPL",
        reason: null
      });
      await submitPromise;
    });

    expect(result.current.ticket.phase).toBe("idle");
    expect(result.current.ticket.message).toBeNull();
    expect(result.current.ticket.details).toEqual([]);
    expect(result.current.ticket.orderId).toBeNull();
  });

  it("keeps structured submit failure details on the ticket state", async () => {
    const submitOrder = vi.fn(async () => {
      throw new ApiError({
        path: "/api/execution/orders/submit",
        status: 422,
        title: "Order validation failed",
        detail: "Quantity exceeds configured order limit.",
        validationIssues: [
          {
            field: "quantity",
            label: "quantity",
            messages: ["Reduce the share count before resubmitting."]
          }
        ]
      });
    });
    const { result } = renderHook(() => useQuickTradeTicket(
      "AAPL", { submitOrder, previewOrder: vi.fn().mockResolvedValue(serverPreview({
        impact: { ...serverPreview().impact!, quantity: "1000" }
      })) }, FUND_ACCOUNT_ID));

    act(() => {
      result.current.updateField("quantity", "1000");
      result.current.updateField("limitPrice", "188.05");
    });
    await waitFor(() => expect(result.current.reviewAcknowledgement.disabled).toBe(false));
    act(() => {
      result.current.setRationale("desk rebalance"); result.current.setReviewAcknowledged(true);
    });

    await act(async () => {
      await result.current.submitTicket({
        preventDefault: vi.fn()
      } as unknown as Parameters<typeof result.current.submitTicket>[0]);
    });

    expect(result.current.ticket.phase).toBe("error");
    expect(result.current.ticket.message).toBe("Quantity exceeds configured order limit.");
    expect(result.current.ticket.details).toEqual([
      "Meridian service returned 422. Open diagnostics for technical details.",
      "Order validation failed",
      "quantity: Reduce the share count before resubmitting."
    ]);
  });
});

describe("useQuickTradeTicket review step", () => {
  function fillTicket(result: { current: ReturnType<typeof useQuickTradeTicket> }) {
    act(() => {
      result.current.updateField("quantity", "10");
      result.current.updateField("limitPrice", "188.05");
    });
  }

  it("preserves sub-cent limit text and rejects fractional quantities that round to whole shares", () => {
    const ticket = { ...initialQuickTicketState, limitPrice: "188.050000000000000001", quantity: "1.000000000000000001" };
    expect(validateQuickTicket(ticket)).toMatch(/whole/);
    expect(buildOrderRequest("AAPL", { ...ticket, quantity: "9007199254740993" })).toMatchObject({
      quantity: "9007199254740993", limitPrice: ticket.limitPrice
    });
    expect(formatTicketPrice(0.00000001)).toBe("0.00000001");
  });

  it("withholds another account's impact and prevents acknowledgement", async () => {
    const quickApi = {
      submitOrder: vi.fn(), previewOrder: vi.fn().mockResolvedValue(serverPreview({
        impact: { ...serverPreview().impact!, fundAccountId: "22222222-2222-4222-8222-222222222222" }
      }))
    };
    const { result } = renderHook(() => useQuickTradeTicket("AAPL", quickApi, FUND_ACCOUNT_ID));
    fillTicket(result);
    await waitFor(() => expect(result.current.consequence.state).toBe("failed"));
    expect(result.current.consequence.estimatedNotional).toBeNull();
    expect(result.current.reviewAcknowledgement.disabled).toBe(true);
  });

  it("retains an unconfirmed quick order until Trading can establish the outcome for its account", async () => {
    const quickApi = {
      submitOrder: vi.fn().mockResolvedValue({ success: false, requiresOrderReconciliation: true }),
      previewOrder: vi.fn().mockResolvedValue(serverPreview())
    };
    const { result, rerender } = renderHook(
      (account: string) => {
        const quick = useQuickTradeTicket("AAPL", quickApi, account);
        const trading = useOrderTicketViewModel({ services: quickApi, fundAccountId: account });
        return { ...quick, trading };
      },
      { initialProps: FUND_ACCOUNT_ID, wrapper: OrderRecoveryProvider }
    );
    fillTicket(result);
    await waitFor(() => expect(result.current.reviewAcknowledgement.disabled).toBe(false));
    act(() => { result.current.setRationale("desk rebalance"); result.current.setReviewAcknowledged(true); });
    const event = { preventDefault: vi.fn() } as unknown as Parameters<typeof result.current.submitTicket>[0];
    await act(async () => { await result.current.submitTicket(event); });
    const id = quickApi.submitOrder.mock.calls[0][0].clientOrderId;
    expect(result.current.consequence.message).toContain(id);
    expect(result.current.trading.serverPreviewError).toContain(id);
    expect(result.current.trading.canSubmit).toBe(false);
    expect(result.current.reviewAcknowledgement.disabled).toBe(true);
    rerender("22222222-2222-4222-8222-222222222222");
    expect(result.current.consequence.message).not.toContain(id);
    expect(result.current.trading.serverPreviewError).toBeNull();
    rerender(FUND_ACCOUNT_ID);
    fillTicket(result);
    expect(result.current.consequence.message).toContain("Do not resubmit");
    await act(async () => { await result.current.submitTicket(event); });
    expect(quickApi.submitOrder).toHaveBeenCalledTimes(1);
    const fetchJournal = vi.fn().mockResolvedValue(Response.json({
      orderId: id, accountId: FUND_ACCOUNT_ID, status: "Filled"
    }));
    vi.stubGlobal("fetch", fetchJournal);
    try {
      act(() => { result.current.trading.refreshServerPreview(); });
      await waitFor(() => expect(result.current.consequence.message).not.toContain(id));
      expect(fetchJournal).toHaveBeenCalledWith(
        `/api/execution/journal/orders/${id}?accountId=${FUND_ACCOUNT_ID.toLowerCase()}`, expect.anything()
      );
    } finally {
      vi.unstubAllGlobals();
    }
  });

  it("drops duplicate clicks and ignores a late receipt after the account changes", async () => {
    let resolve!: (response: OrderResult) => void;
    const pending = new Promise<OrderResult>(done => { resolve = done; });
    const quickApi = { submitOrder: vi.fn(() => pending), previewOrder: vi.fn().mockResolvedValue(serverPreview()) };
    const { result, rerender } = renderHook(
      (account: string) => useQuickTradeTicket("AAPL", quickApi, account), { initialProps: FUND_ACCOUNT_ID }
    );
    fillTicket(result);
    await waitFor(() => expect(result.current.reviewAcknowledgement.disabled).toBe(false));
    act(() => { result.current.setRationale("desk rebalance"); result.current.setReviewAcknowledged(true); });
    const submit = result.current.submitTicket;
    const event = { preventDefault: vi.fn() } as unknown as Parameters<typeof submit>[0];
    act(() => { void submit(event); void submit(event); });
    expect(quickApi.submitOrder).toHaveBeenCalledTimes(1);
    rerender("22222222-2222-4222-8222-222222222222");
    await act(async () => {
      await submit(event);
      resolve({ success: true, orderId: "ORD-A", reason: null });
      await pending;
    });
    expect(quickApi.submitOrder).toHaveBeenCalledTimes(1);
    expect(result.current.ticket.receipt).toBeNull();
    expect(result.current.ticket.acknowledged).toBe(false);
  });

  it("refuses to preview or submit without an operating fund account", async () => {
    const quickApi = { submitOrder: vi.fn(), previewOrder: vi.fn().mockResolvedValue(serverPreview()) };
    const { result } = renderHook(() => useQuickTradeTicket("AAPL", quickApi, null));
    fillTicket(result);

    await waitForAsyncEffects();
    expect(quickApi.previewOrder).not.toHaveBeenCalled();
    expect(result.current.reviewAcknowledgement.disabledReason).toBe(
      "Choose a fund account in the scope bar before trading from Live Quotes.");
    expect(result.current.submitCommand.disabled).toBe(true);
    expect(result.current.consequence.fundAccountId).toBeNull();
  });

  it("previews under the fund account and blocks acknowledgement when execution controls would refuse", async () => {
    const quickApi = {
      submitOrder: vi.fn(),
      previewOrder: vi.fn().mockResolvedValue(serverPreview({
        canSubmit: false,
        checks: [{ code: "buying-power", status: "Failed", message: "Insufficient buying power." }]
      }))
    };
    const { result } = renderHook(() => useQuickTradeTicket("AAPL", quickApi, FUND_ACCOUNT_ID));
    fillTicket(result);

    await waitFor(() => expect(result.current.consequence.state).toBe("blocked"));
    expect(quickApi.previewOrder.mock.calls[0]?.[0]).toMatchObject({ symbol: "AAPL", ...submittedUnderPreview });
    expect(result.current.reviewAcknowledgement.disabled).toBe(true);
    expect(result.current.reviewAcknowledgement.disabledReason).toContain("would refuse this order");
    expect(result.current.consequence.checks).toEqual([
      { code: "buying-power", status: "Failed", message: "Insufficient buying power." }
    ]);
  });

  it("submits under the previewed client order id, keeps a receipt and previews again under a new id", async () => {
    const quickApi = {
      submitOrder: vi.fn().mockResolvedValue({ success: true, orderId: "ORD-9", reason: null }),
      previewOrder: vi.fn().mockResolvedValue(serverPreview({ fingerprint: "fp-ack" }))
    };
    const { result } = renderHook(() => useQuickTradeTicket("AAPL", quickApi, FUND_ACCOUNT_ID));
    fillTicket(result);
    await waitFor(() => expect(result.current.reviewAcknowledgement.disabled).toBe(false));
    act(() => { result.current.setRationale("desk rebalance"); result.current.setReviewAcknowledged(true); });
    expect(result.current.ticket.acknowledgedPreview).toBe("fp-ack");

    await act(async () => {
      await result.current.submitTicket({ preventDefault: vi.fn() } as unknown as Parameters<typeof result.current.submitTicket>[0]);
    });

    const previewedId = quickApi.previewOrder.mock.calls[0]?.[0].clientOrderId;
    expect(quickApi.submitOrder.mock.calls[0]?.[0]).toMatchObject({ clientOrderId: previewedId, previewRevision: "review-v1" });
    expect(result.current.ticket.receipt).toMatchObject({
      outcome: "accepted",
      order: "Buy 10 AAPL limit @ 188.05",
      fundAccountId: FUND_ACCOUNT_ID,
      clientOrderId: previewedId,
      orderId: "ORD-9",
      previewFingerprint: "fp-ack",
      estimatedNotional: "1880.50",
      currency: "USD",
      rationale: "desk rebalance"
    });
    expect(result.current.ticket.rationale).toBe("");
    await waitFor(() => expect(quickApi.previewOrder).toHaveBeenCalledTimes(2));
    expect(quickApi.previewOrder.mock.calls[1]?.[0].clientOrderId).not.toBe(previewedId);
  });

  it("does not let an acknowledgement given against one preview submit another", () => {
    const previewState = (fingerprint: string, revision: string) => ({
      preview: serverPreview({ fingerprint, impact: { ...serverPreview().impact!, revision } }), loading: false, error: null, expired: false,
      clientOrderId: "meridian-1", blockedReason: null, renew: vi.fn()
    });
    const build = (fingerprint: string, revision = "review-v1") => buildQuickTradeTicketViewModel({
      activeSymbol: "AAPL",
      fundAccountId: FUND_ACCOUNT_ID,
      preview: previewState(fingerprint, revision),
      ticket: { ...initialQuickTicketState, quantity: "10", limitPrice: "188.05", acknowledged: true, acknowledgedPreview: "fp-first", acknowledgedRevision: "review-v1", rationale: "desk rebalance" },
      seedTicket: vi.fn(),
      updateField: vi.fn(),
      setReviewAcknowledged: vi.fn(),
      submitTicket: vi.fn(),
      resetTicket: vi.fn()
    });

    expect(build("fp-first").submitCommand.disabled).toBe(false);
    expect(build("fp-first", "review-v2").submitCommand.disabled).toBe(true);
    const superseded = build("fp-second");
    expect(superseded.reviewAcknowledgement.checked).toBe(false);
    expect(superseded.submitCommand.disabledReason).toBe("Review and acknowledge the ticket before submitting.");
  });

  it("re-runs expired checks for the unchanged ticket under a new client order id", async () => {
    const quickApi = {
      submitOrder: vi.fn(),
      previewOrder: vi.fn()
        .mockResolvedValueOnce(serverPreview({ fingerprint: "fp-old", expiresAt: "2000-01-01T00:00:00Z" }))
        .mockResolvedValue(serverPreview({ fingerprint: "fp-new" }))
    };
    const { result } = renderHook(() => useQuickTradeTicket("AAPL", quickApi, FUND_ACCOUNT_ID));
    fillTicket(result);
    await waitFor(() => expect(result.current.consequence.state).toBe("expired"));
    expect(result.current.consequence.canRerun).toBe(true);
    expect(result.current.reviewAcknowledgement.disabled).toBe(true);

    act(() => result.current.rerunChecks());

    await waitFor(() => expect(result.current.consequence.state).toBe("ready"));
    expect(result.current.consequence.canRerun).toBe(false);
    expect(result.current.reviewAcknowledgement.disabled).toBe(false);
    const [first, second] = quickApi.previewOrder.mock.calls.map((call) => call[0]);
    expect(second).toMatchObject({ symbol: first.symbol, quantity: first.quantity, limitPrice: first.limitPrice });
    expect(second.clientOrderId).not.toBe(first.clientOrderId);
  });

  it("requires a reason that is not part of the preview and sends it as order metadata", async () => {
    const quickApi = {
      submitOrder: vi.fn().mockResolvedValue({ success: true, orderId: "ORD-R", reason: null }),
      previewOrder: vi.fn().mockResolvedValue(serverPreview())
    };
    const { result } = renderHook(() => useQuickTradeTicket("AAPL", quickApi, FUND_ACCOUNT_ID));
    fillTicket(result);
    await waitFor(() => expect(result.current.reviewAcknowledgement.disabled).toBe(false));
    act(() => result.current.setReviewAcknowledged(true));

    expect(result.current.submitCommand.disabledReason).toBe("Write the reason for this order. It is recorded with the order.");
    act(() => result.current.setRationale("   "));
    expect(result.current.rationale.problem).toContain("Write the reason");
    act(() => result.current.setRationale("x".repeat(1001)));
    expect(result.current.rationale.problem).toContain("1000 characters");

    act(() => result.current.setRationale("  hedge the earnings print  "));
    // Editing the reason neither re-previews nor withdraws the acknowledgement.
    expect(result.current.reviewAcknowledgement.checked).toBe(true);
    expect(result.current.submitCommand.disabled).toBe(false);
    expect(quickApi.previewOrder).toHaveBeenCalledTimes(1);
    expect(quickApi.previewOrder.mock.calls[0]?.[0].metadata).toBeUndefined();

    await act(async () => {
      await result.current.submitTicket({ preventDefault: vi.fn() } as unknown as Parameters<typeof result.current.submitTicket>[0]);
    });
    expect(quickApi.submitOrder.mock.calls[0]?.[0].metadata).toEqual({ operatorRationale: "hedge the earnings print" });
    expect(result.current.ticket.receipt?.rationale).toBe("hedge the earnings print");
  });

  it("records a parked order in the receipt with its escalation", async () => {
    const quickApi = {
      submitOrder: vi.fn().mockResolvedValue({
        success: false, orderId: "ORD-P", reason: null, requiresApproval: true, escalationId: "esc-7"
      }),
      previewOrder: vi.fn().mockResolvedValue(serverPreview({ requiresApproval: true }))
    };
    const { result } = renderHook(() => useQuickTradeTicket("AAPL", quickApi, FUND_ACCOUNT_ID));
    fillTicket(result);
    await waitFor(() => expect(result.current.consequence.state).toBe("ready"));
    expect(result.current.consequence.message).toContain("park for a risk approval");
    act(() => { result.current.setRationale("desk rebalance"); result.current.setReviewAcknowledged(true); });
    await act(async () => {
      await result.current.submitTicket({ preventDefault: vi.fn() } as unknown as Parameters<typeof result.current.submitTicket>[0]);
    });

    expect(result.current.ticket.phase).toBe("parked");
    expect(result.current.ticket.receipt).toMatchObject({ outcome: "parked", escalationId: "esc-7", orderId: "ORD-P" });
  });
});

describe("buildLiveQuotesMarketViewModel", () => {
  it("keeps FX pips and small crypto prices distinct on the book and tape", () => {
    const bookFor = (symbol: string, bidPrice: number, askPrice: number, spread: number) => {
      const quote = { ...quoteFixture.quote, symbol, bidPrice, askPrice, spread, session: null };
      const print = { ...tradesWithPrintsFixture.trades[0], symbol, price: bidPrice };
      return buildLiveQuotesMarketViewModel({
        activeSymbol: symbol, quote: { data: { ...quoteFixture, symbol, quote }, error: null },
        trades: { data: { ...tradesFixture, symbol, count: 1, trades: [print] }, error: null },
        orderbook: { data: null, error: null }, refreshing: false, tradeTableLimit: 25
      });
    };
    const fx = bookFor("EUR/USD", 1.08421, 1.08423, 0.00002);
    expect(fx.bboPanels.map(panel => panel.priceLabel)).toEqual(["1.08421", "1.08423"]);
    expect(fx.quoteMetrics.find(row => row.id === "spread")?.value).toBe("0.00002");
    const crypto = bookFor("SYN/USD", 0.000012, 0.000013, 0.000001);
    expect(crypto.bboPanels[0].priceLabel).toBe("0.000012");
    expect(crypto.tradeDisplayRows[0].ariaLabel).toContain("0.000012");
    expect(crypto.priceChart.lastPriceLabel).toBe("0.000012");
  });

  it("keeps prints reported through different FINRA facilities individually selectable", () => {
    const print = (reportingFacilityId: number) => ({
      ...tradesWithPrintsFixture.trades[0], symbol: "AAPL", streamId: "7", venue: "FINRA_TRF",
      sequenceNumber: 800 + reportingFacilityId, price: 25, exactSize: 0.75,
      origin: {
        feed: "stocks:live", tradingDate: "2026-12-07", tradeId: "7", tape: "A", reportingFacilityId,
        exchange: { id: 4, assetClass: "stocks", name: "FINRA", mic: null, operatingMic: null,
          type: "TRF", referenceRevision: null, isReportingFacility: true },
        participantTime: null, reportingFacilityTime: null, isOffExchange: true
      }
    });
    const prints = [print(12), print(13)];
    const market = buildLiveQuotesMarketViewModel({
      activeSymbol: "AAPL", quote: { data: null, error: null },
      trades: { data: { ...tradesFixture, trades: prints, count: 2 }, error: null },
      orderbook: { data: null, error: null }, refreshing: false, tradeTableLimit: 25,
      selectedTradeId: liveQuoteTradeId(prints[1])
    });
    expect(liveQuoteTradeId(prints[0])).not.toBe(liveQuoteTradeId(prints[1]));
    expect(market.tradeDisplayRows.map(row => row.expanded)).toEqual([false, true]);
    expect(market.selectedTradeDetail?.subtitle).toContain("TRF 13");
    expect(market.tradeDisplayRows[0].ariaLabel).toContain("TRF 12");
  });

  it("shows a pushed book before the first poll and respects a later empty capture", () => {
    const snapshotQuote = {
      ...quoteFixture.quote, lastPrice: null, lastSize: null, lastTradeTimestamp: null
    };
    const args = {
      activeSymbol: "AAPL", snapshotQuote, snapshotAt: quoteFixture.timestamp, currentFrame: true,
      trades: { data: null, error: null }, orderbook: { data: null, error: null },
      refreshing: true, tradeTableLimit: 25
    };
    const early = buildLiveQuotesMarketViewModel({ ...args, quote: { data: null, error: null } });
    expect(early.quoteState.showData).toBe(true);
    expect(early.quoteRow?.bidPrice).toBe(188.05);
    const cached = buildLiveQuotesMarketViewModel({ ...args, currentFrame: false, quote: { data: null, error: null } });
    expect(cached.quoteState.status).toBe("loading");
    const later = buildLiveQuotesMarketViewModel({
      ...args,
      quote: { data: { ...quoteFixture, quote: null, timestamp: "2026-05-08T15:00:01Z" }, error: null }
    });
    expect(later.quoteRow).toBeNull();
    const workspace = buildLiveMarketDataWorkspaceViewModel({
      market: later, symbolSet: ["AAPL"], selectedSymbol: "AAPL",
      snapshot: { data: { timestamp: args.snapshotAt, count: 1, quotes: [snapshotQuote] }, error: null },
      snapshotRefreshing: false, paused: false, selectSymbol: vi.fn(), removeSelectedSymbol: vi.fn(),
      loadStarterSet: vi.fn(), pinSymbolSet: vi.fn(), togglePaused: vi.fn()
    });
    expect(workspace.matrixRows[0].bidLabel).toBe(LIVE_QUOTES_EMPTY_VALUE);
  });

  it("orders unsequenced price changes by capture without reopening a withdrawn side", () => {
    const quote = { ...quoteFixture.quote, streamId: "ALPACA", sequenceNumber: 15, isProviderSequence: false };
    const update = {
      ...quote, sequenceNumber: 1, bidPrice: 188.04, bidSize: 300, venue: "XASE",
      lastPrice: null, lastSize: null, lastTradeTimestamp: null
    };
    const args = {
      activeSymbol: "AAPL", snapshotQuote: update, snapshotAt: "2026-05-08T15:00:00.0000001Z",
      trades: { data: null, error: null }, orderbook: { data: null, error: null },
      refreshing: false, tradeTableLimit: 25
    };
    const market = buildLiveQuotesMarketViewModel({
      ...args, quote: { data: { ...quoteFixture, quote }, error: null }
    });
    expect(market.quoteRow).toMatchObject({ bidPrice: 188.04, bidSize: 300, venue: "XASE" });
    const withdrawn = { ...quote, sequenceNumber: 1, askPrice: 0, askSize: 0, midPrice: null, spread: null };
    const kept = buildLiveQuotesMarketViewModel({
      ...args, snapshotQuote: { ...update, sequenceNumber: 999 },
      quote: { data: { ...quoteFixture, quote: withdrawn }, error: null }
    });
    expect(kept.quoteRow?.askPrice).toBe(0);
  });

  it("keeps delayed tape and session values out of an IEX book after a quote-only handoff", () => {
    const origin = {
      feed: "iex", sizeUnit: "RoundLots" as const, bidExchange: null, askExchange: null,
      participantTime: null, indicators: null, condition: null, tape: null
    };
    const polled = { ...quoteFixture.quote, streamId: "ALPACA", origin, session: null };
    const delayed = {
      ...quoteFixture.quote, streamId: "ALPACA", origin: { ...origin, feed: "delayed_sip" },
      timestamp: "2026-05-08T14:45:00Z", lastPrice: 190, lastSize: 100, lastTradeTimestamp: "2026-05-08T14:44:59Z"
    };
    const print = {
      ...tradesWithPrintsFixture.trades[0], symbol: "AAPL", streamId: "ALPACA", price: 190,
      origin: { feed: "delayed_sip", tradingDate: "2026-05-08", tradeId: "18", tape: "A", exchange: null,
        reportingFacilityId: null, participantTime: null, reportingFacilityTime: null, isOffExchange: null }
    };
    const market = buildLiveQuotesMarketViewModel({
      activeSymbol: "AAPL", quote: { data: { ...quoteFixture, quote: polled }, error: null },
      snapshotQuote: delayed, snapshotAt: "2026-05-08T15:00:01Z",
      trades: { data: { ...tradesFixture, trades: [print], count: 1 }, error: null },
      orderbook: { data: null, error: null }, refreshing: false, tradeTableLimit: 25
    });
    expect(market.quoteRow?.origin?.feed).toBe("iex");
    expect(market.sessionStats).toBeNull();
    expect(market.tradeHistory[0]?.price).toBe(190);
    expect(market.priceChart.description).toContain("Delayed SIP");
    expect(market.priceChart.description).not.toContain("iex");
    const workspace = buildLiveMarketDataWorkspaceViewModel({
      market, symbolSet: ["AAPL"], selectedSymbol: "AAPL", snapshot: { data: null, error: null },
      snapshotRefreshing: false, paused: false, selectSymbol: vi.fn(), removeSelectedSymbol: vi.fn(),
      loadStarterSet: vi.fn(), pinSymbolSet: vi.fn(), togglePaused: vi.fn()
    });
    expect(workspace.matrixRows[0]?.lastLabel).toBe(LIVE_QUOTES_EMPTY_VALUE);
  });

  it("distinguishes native prints even when the numeric sequence and timestamp coincide", () => {
    const origin = {
      feed: "sip", tradingDate: "2026-12-07", tradeId: "930120250123456789", tape: "A",
      exchange: null, reportingFacilityId: null, participantTime: null, reportingFacilityTime: null, isOffExchange: null
    };
    const print = { ...tradesWithPrintsFixture.trades[0], streamId: "ALPACA", venue: "V", sequenceNumber: 12, origin };
    const id = liveQuoteTradeId(print);
    expect(liveQuoteTradeId({ ...print, sequenceNumber: 13 })).toBe(id);
    expect(liveQuoteTradeId({ ...print, venue: "Q" })).not.toBe(id);
    expect(tradeQuantityUnit({ ...print, streamId: "POLYGON", origin: { ...origin, feed: "options:delayed" } })).toBe("contracts");
    expect(tradeQuantityUnit({ ...print, streamId: "14272084", symbol: "SYN/USD", origin: { ...origin, feed: "crypto:live" } })).toBe("SYN");
    for (const fields of [{ feed: "iex" }, { tape: "C" }, { tradeId: "930120250123456790" }]) {
      expect(liveQuoteTradeId({ ...print, origin: { ...origin, ...fields } })).not.toBe(id);
    }
  });

  it("keeps currency pairs distinct from unqualified tickers and rejects malformed pairs", () => {
    expect(normalizeLiveQuoteSymbols("syn/usd, SYNUSD SYN/USD SYN//USD ../USD /SYN SYN/ BRK/B"))
      .toEqual(["SYN/USD", "SYNUSD", "BRK/B"]);
  });

  it("distinguishes unsequenced option arrivals and names the asset on crypto prints", () => {
    const tape = (symbol: string, streamId: string, size: number) => {
      const print = { ...tradesWithPrintsFixture.trades[0], symbol, streamId, size, sequenceNumber: 0 };
      return buildLiveQuotesMarketViewModel({
        activeSymbol: symbol, quote: { data: null, error: null },
        trades: { data: { ...tradesFixture, symbol, trades: [{ ...print, arrivalId: "abc" }, { ...print, arrivalId: "def" }], count: 2 }, error: null },
        orderbook: { data: null, error: null }, refreshing: false, tradeTableLimit: 25, selectedTradeId: "arrival-def"
      });
    };
    const contracts = tape("ABCDEF261218C00025000", "ALPACA:Options:opra", 4);
    expect(contracts.tradeDisplayRows.map((row) => row.expanded)).toEqual([false, true]);
    expect(contracts.selectedTradeDetail?.description).toContain("4 contracts printed");
    const crypto = tape("SYN/USD", "ALPACA:Crypto:us", 0.000000001);
    expect(crypto.selectedTradeDetail?.description).toContain("0.000000001 SYN printed");
    expect(crypto.tradeDisplayRows[0].ariaLabel).toContain("0.000000001 SYN at");
  });

  it("orders the last sale by tape capture independently of the selected book", () => {
    const snapshotAt = "2026-05-08T15:00:02Z";
    const pollAt = "2026-05-08T15:00:03Z";
    const check = (snapshotPrice: number | null, tapePrice: number | null, tapeAt: string, error: string | null = null) => {
      const quote = { ...quoteFixture.quote, session: snapshotPrice === null ? null : quoteFixture.quote.session };
      const snapshotQuote = {
        ...quote, lastPrice: snapshotPrice, lastSize: snapshotPrice === null ? null : 75,
        lastTradeTimestamp: snapshotPrice === null ? null : quoteFixture.timestamp
      };
      const prints = tapePrice === null ? [] : [{ ...tradesWithPrintsFixture.trades[0]!, price: tapePrice }];
      const market = buildLiveQuotesMarketViewModel({
        activeSymbol: "AAPL", quote: { data: { ...quoteFixture, quote, timestamp: pollAt }, error: null },
        snapshotQuote, snapshotAt, trades: {
          data: { ...tradesFixture, trades: prints, count: prints.length, timestamp: tapeAt }, error
        },
        orderbook: { data: null, error: null }, refreshing: false, tradeTableLimit: 25
      });
      const workspace = buildLiveMarketDataWorkspaceViewModel({
        market, symbolSet: ["AAPL"], selectedSymbol: "AAPL",
        snapshot: { data: { timestamp: snapshotAt, count: 1, quotes: [snapshotQuote] }, error: null },
        snapshotRefreshing: false, paused: false, selectSymbol: vi.fn(), removeSelectedSymbol: vi.fn(),
        loadStarterSet: vi.fn(), pinSymbolSet: vi.fn(), togglePaused: vi.fn()
      });
      return { last: workspace.matrixRows[0]?.lastLabel, session: market.sessionStats };
    };
    const older = "2026-05-08T15:00:01Z";
    const later = "2026-05-08T15:00:04Z";
    expect(check(null, 25, older, "trade refresh failed").last).toBe(LIVE_QUOTES_EMPTY_VALUE);
    expect(check(null, 25, older).last).toBe(LIVE_QUOTES_EMPTY_VALUE);
    expect(check(24.75, 25, older).last).toBe("24.75");
    expect(check(24.75, 25, snapshotAt).last).toBe("24.75");
    expect(check(25, 24.75, later).last).toBe("24.75");
    expect(check(25, null, later)).toEqual({ last: LIVE_QUOTES_EMPTY_VALUE, session: null });
  });

  it("retires the session banner on a later cancellation without an intervening book change", () => {
    const cancelled = { ...quoteFixture.quote, session: null, lastPrice: null, lastSize: null, lastTradeTimestamp: null };
    const marketFor = (snapshotAt: string) => buildLiveQuotesMarketViewModel({
      activeSymbol: "AAPL", quote: { data: quoteFixture, error: null }, snapshotQuote: cancelled, snapshotAt,
      trades: { data: tradesFixture, error: null }, orderbook: { data: null, error: null },
      refreshing: false, tradeTableLimit: 25
    });
    const after = marketFor("2026-05-08T15:00:00.0000001Z");
    expect(after.quoteRow?.bidPrice).toBe(188.05);
    expect(after.quoteRow?.session).toBeNull();
    expect(after.sessionStats).toBeNull();
    expect(marketFor("2026-05-08T14:59:59.9999999Z").sessionStats).not.toBeNull();
  });

  it("keeps side venues, lot basis and a newer withdrawal consistent with the order shortcuts", () => {
    const timestamp = new Date().toISOString();
    const full = {
      ...quoteFixture.quote, timestamp, lastPrice: 188, lastSize: 10, lastTradeTimestamp: timestamp,
      origin: {
        feed: "stocks", sizeUnit: "RoundLots" as const, bidExchange: null, askExchange: null,
        bidExchangeCode: "XASE", askExchangeCode: "XNAS", participantTime: null,
        condition: null, indicators: null, tape: null
      }
    };
    const marketFor = (snapshotQuote: typeof full) => buildLiveQuotesMarketViewModel({
      activeSymbol: "AAPL", quote: { data: quoteFixture, error: null }, snapshotQuote,
      trades: { data: tradesFixture, error: null }, orderbook: { data: null, error: null },
      refreshing: false, tradeTableLimit: 25
    });
    const fullMarket = marketFor(full);
    expect(fullMarket.venueLabel).toBe("XASE / XNAS");
    expect(fullMarket.bboPanels.map((panel) => panel.sizeLabel)).toEqual(["200 round lots · XASE", "150 round lots · XNAS"]);
    const bid = { ...full, askPrice: 0, askSize: 0, sequenceNumber: 43 };
    const halfMarket = marketFor(bid);
    expect(halfMarket.bboPanels[1]).toMatchObject({ price: 0, priceLabel: "No ask", sizeLabel: LIVE_QUOTES_EMPTY_VALUE });
    expect(halfMarket.quoteMetrics.slice(0, 2).map((row) => row.value)).toEqual([LIVE_QUOTES_EMPTY_VALUE, LIVE_QUOTES_EMPTY_VALUE]);
    const empty = { ...bid, bidPrice: 0, bidSize: 0, sequenceNumber: 44 };
    const workspace = buildLiveMarketDataWorkspaceViewModel({
      market: marketFor(empty), symbolSet: ["AAPL"], selectedSymbol: "AAPL",
      snapshot: { data: { timestamp, count: 1, quotes: [full] }, error: null },
      snapshotRefreshing: false, paused: false, selectSymbol: vi.fn(), removeSelectedSymbol: vi.fn(),
      loadStarterSet: vi.fn(), pinSymbolSet: vi.fn(), togglePaused: vi.fn()
    });
    expect(workspace.matrixRows[0]).toMatchObject({
      stateLabel: "Empty market", stateTone: "warning", venueLabel: "Unreported",
      bidLabel: LIVE_QUOTES_EMPTY_VALUE, askLabel: LIVE_QUOTES_EMPTY_VALUE, spreadLabel: LIVE_QUOTES_EMPTY_VALUE
    });
    expect(workspace.selectedDetail.fields.find((entry) => entry.id === "mid")?.value).toBe(LIVE_QUOTES_EMPTY_VALUE);
  });

  it("uses fractional base units and identifies delayed SIP even on a newly received snapshot", () => {
    const timestamp = new Date().toISOString();
    const fractional = {
      ...quoteFixture.quote, timestamp, symbol: "SYN/USD", bidSize: 0, askSize: 1,
      lastPrice: null, lastSize: null, lastTradeTimestamp: null,
      origin: {
        feed: "us", sizeUnit: "BaseAsset" as const, bidExchange: null, askExchange: null,
        participantTime: null, condition: null, indicators: null, tape: null,
        exactBidSize: 0.000000001, exactAskSize: 1.23456789
      }
    };
    const market = buildLiveQuotesMarketViewModel({
      activeSymbol: fractional.symbol, quote: { data: { symbol: fractional.symbol, timestamp, quote: fractional }, error: null },
      snapshotQuote: fractional,
      trades: { data: null, error: null }, orderbook: { data: null, error: null },
      refreshing: false, tradeTableLimit: 25
    });
    expect(market.bboPanels.map((entry) => entry.sizeLabel)).toEqual(["0.000000001 SYN", "1.23456789 SYN"]);
    const venue = { id: 44, assetClass: "forex", mic: null, operatingMic: null, name: null, type: null, referenceRevision: null, isReportingFacility: false };
    const currency = {
      ...fractional, symbol: "USD/EUR", askSize: 0,
      origin: { ...fractional.origin, feed: "forex:live", sizeUnit: "Unknown" as const, sizesUnavailable: true,
        exactBidSize: null, exactAskSize: null, bidExchange: venue, askExchange: venue }
    };
    const prices = buildLiveQuotesMarketViewModel({
      activeSymbol: currency.symbol, quote: { data: { symbol: currency.symbol, timestamp, quote: currency }, error: null },
      snapshotQuote: currency, trades: { data: null, error: null }, orderbook: { data: null, error: null },
      refreshing: false, tradeTableLimit: 25
    });
    expect(prices.bboPanels[0].priceLabel).toBe("188.05");
    expect(prices.bboPanels[0].sizeLabel).toBe(`${LIVE_QUOTES_EMPTY_VALUE} · ID 44`);
    const delayed = {
      ...fractional, symbol: "AAPL", bidSize: 200, askSize: 120,
      origin: { ...fractional.origin, feed: "delayed_sip", sizeUnit: "RoundLots" as const, exactBidSize: null, exactAskSize: null }
    };
    const workspace = buildLiveMarketDataWorkspaceViewModel({
      market, symbolSet: [fractional.symbol, delayed.symbol], selectedSymbol: fractional.symbol,
      snapshot: { data: { timestamp, count: 2, quotes: [fractional, delayed] }, error: null },
      snapshotRefreshing: false, paused: false, selectSymbol: vi.fn(), removeSelectedSymbol: vi.fn(),
      loadStarterSet: vi.fn(), pinSymbolSet: vi.fn(), togglePaused: vi.fn()
    });
    expect(workspace.matrixRows.find((row) => row.symbol === "AAPL")).toMatchObject({ stateLabel: "Delayed", stateTone: "warning" });
    expect(workspace.diagnostics.connectionQualityLabel).toBe("Meridian responding");
    expect(workspace.diagnostics.summary).toContain("source timestamp");
    const row = workspace.matrixRows.find((entry) => entry.symbol === fractional.symbol);
    expect(row?.bidLabel).toContain("x 0.000000001");
    expect(row?.ariaLabel).toContain("x 1.23456789");
  });

  it("separates initial loading from empty quote, depth, and trades states", () => {
    const vm = buildLiveQuotesMarketViewModel({
      activeSymbol: "AAPL",
      quote: { data: null, error: null },
      trades: { data: null, error: null },
      orderbook: { data: null, error: null },
      refreshing: true,
      tradeTableLimit: 25
    });

    expect(vm.quoteState).toMatchObject({
      status: "loading",
      role: "status",
      message: "Loading quote data for AAPL…",
      showData: false
    });
    expect(vm.orderbookState).toMatchObject({
      status: "loading",
      role: "status",
      message: "Loading depth for AAPL…",
      showData: false
    });
    expect(vm.tradesState).toMatchObject({
      status: "loading",
      role: "status",
      message: "Loading recent trades for AAPL…",
      showData: false
    });
  });

  it("uses the design-system unavailable-value marker for missing market data", () => {
    expect(formatMarketPrice(null)).toBe(LIVE_QUOTES_EMPTY_VALUE);
    expect(formatMarketSize(undefined)).toBe(LIVE_QUOTES_EMPTY_VALUE);
    expect(formatMarketTime("not-a-date")).toBe(LIVE_QUOTES_EMPTY_VALUE);
    expect(formatMarketTime("2026-05-08T15:00:00.123Z")).toBe("May 8, 2026, 15:00:00.123 UTC");

    const vm = buildLiveQuotesMarketViewModel({
      activeSymbol: "AAPL",
      quote: {
        data: {
          ...quoteFixture,
          quote: {
            ...quoteFixture.quote,
            midPrice: null,
            spread: null,
            sequenceNumber: Number.NaN,
            streamId: null
          }
        },
        error: null
      },
      trades: { data: tradesFixture, error: null },
      orderbook: { data: { ...orderbookFixture, bids: [], asks: [] }, error: null },
      refreshing: false,
      tradeTableLimit: 25
    });

    expect(vm.quoteMetrics.map((metric) => [metric.label, metric.value])).toEqual([
      ["Mid", LIVE_QUOTES_EMPTY_VALUE],
      ["Spread", LIVE_QUOTES_EMPTY_VALUE],
      ["Sequence", LIVE_QUOTES_EMPTY_VALUE],
      ["Stream", LIVE_QUOTES_EMPTY_VALUE]
    ]);
    expect(vm.priceChart).toMatchObject({
      lastPriceLabel: LIVE_QUOTES_EMPTY_VALUE,
      changeLabel: `${LIVE_QUOTES_EMPTY_VALUE} (${LIVE_QUOTES_EMPTY_VALUE})`,
      statusMessage: "No recent prints available for AAPL."
    });
  });

  it("keeps session-stat presentation state in the market view model", () => {
    const sessionStats = buildLiveQuotesSessionStatsViewModel("AAPL", quoteFixture.quote.session);

    expect(sessionStats).toMatchObject({
      id: "live-quotes-session-stats",
      ariaLabel: "AAPL session statistics",
      descriptionId: "live-quotes-session-stats-description",
      periodLabel: "Observed trades",
      dateLabel: "Session 2026-05-08",
      changeLabel: "+1.06 (+0.57%)",
      changeAriaLabel: "Session change +1.06 (+0.57%)",
      changeTone: "positive",
      description: "Session 2026-05-08 trades from May 8, 2026, 13:30:00.000 UTC to May 8, 2026, 14:59:59.000 UTC. Provider bars may use different trades for prices and VWAP."
    });
    expect(sessionStats?.stats.map((stat) => [stat.label, stat.value])).toEqual([
      ["Open", "187.00"],
      ["High", "188.50"],
      ["Low", "186.80"],
      ["VWAP", "187.74"],
      ["Volume", "1.25M"]
    ]);

    const flatSessionStats = buildLiveQuotesSessionStatsViewModel("MSFT", {
      ...quoteFixture.quote.session,
      change: 0,
      changePercent: null,
      volume: 950
    });

    expect(flatSessionStats).toMatchObject({
      changeLabel: "0.00 (Not available)",
      changeTone: "default"
    });
    expect(flatSessionStats?.stats.find((stat) => stat.id === "volume")?.value).toBe("950");
    expect(buildLiveQuotesSessionStatsViewModel("AAPL", null)).toBeNull();
  });

  it("models empty market-data panels after a completed fetch returns no rows", () => {
    const vm = buildLiveQuotesMarketViewModel({
      activeSymbol: "AAPL",
      quote: { data: null, error: null },
      trades: { data: tradesFixture, error: null },
      orderbook: { data: { ...orderbookFixture, bids: [], asks: [] }, error: null },
      refreshing: false,
      tradeTableLimit: 25
    });

    expect(vm.quoteState.status).toBe("empty");
    expect(vm.quoteState.message).toBe("No quote data available for AAPL.");
    expect(vm.quoteState.showData).toBe(false);
    expect(vm.orderbookState.status).toBe("empty");
    expect(vm.tradesState.status).toBe("empty");
    expect(vm.tradesDescription).toBe("Recent prints");
  });

  it("models ready quote, depth, and trades evidence with bounded trade rows", () => {
    const trade = {
      symbol: "AAPL",
      timestamp: "2026-05-08T15:00:00.000Z",
      price: 188.07,
      size: 100,
      aggressor: "Buy",
      sequenceNumber: 1,
      streamId: null,
      venue: "NASDAQ"
    };

    const vm = buildLiveQuotesMarketViewModel({
      activeSymbol: "AAPL",
      quote: { data: quoteFixture, error: null },
      trades: { data: { ...tradesFixture, trades: [trade, { ...trade, sequenceNumber: 2 }] }, error: null },
      orderbook: { data: orderbookFixture, error: null },
      refreshing: false,
      tradeTableLimit: 1
    });

    expect(vm.quoteState.status).toBe("ready");
    expect(vm.quoteState.showData).toBe(true);
    expect(vm.orderbookState.status).toBe("ready");
    expect(vm.tradesState.status).toBe("ready");
    expect(vm.tradeRows).toHaveLength(1);
    expect(vm.tradeDisplayRows[0]).toMatchObject({
      priceLabel: "188.07",
      sizeLabel: "100",
      aggressorTone: "positive",
      venueLabel: "NASDAQ"
    });
    expect(vm.venueLabel).toBe("NASDAQ");
    expect(vm.lastUpdateLabel).toBe("May 8, 2026, 15:00:00.000 UTC");
  });

  it("keeps recent-trade row selection and detail state in the view model", () => {
    const selectTrade = vi.fn();
    const selectedId = "11-2026-05-08T15:00:01.000Z";

    const vm = buildLiveQuotesMarketViewModel({
      activeSymbol: "AAPL",
      quote: { data: quoteFixture, error: null },
      trades: { data: tradesWithTwoPrintsFixture, error: null },
      orderbook: { data: orderbookFixture, error: null },
      refreshing: false,
      selectedTradeId: selectedId,
      selectTrade,
      tradeTableLimit: 25
    });

    expect(vm.selectedTradeId).toBe(selectedId);
    expect(vm.selectTrade).toBe(selectTrade);
    expect(vm.tradeDisplayRows[0]).toMatchObject({
      id: selectedId,
      expanded: true,
      detailPanelId: "live-quotes-trade-detail",
      selectAriaLabel: "Inspect AAPL trade 11 at 188.08"
    });
    expect(vm.tradeDisplayRows[1]).toMatchObject({
      expanded: false,
      detailPanelId: "live-quotes-trade-detail"
    });
    expect(vm.selectedTradeDetail).toMatchObject({
      title: "AAPL print 11",
      statusLabel: "Sell",
      statusBadgeVariant: "warning",
      ariaLabel: "AAPL trade 11 detail"
    });
    expect(vm.selectedTradeDetail?.fields.map((field) => field.label)).toEqual([
      "Price",
      "Size",
      "Sequence",
      "Stream",
      "Venue",
      "Timestamp"
    ]);
    expect(vm.selectedTradeDetail?.fields.find((field) => field.label === "Timestamp")?.value)
      .toBe("May 8, 2026, 15:00:01.000 UTC");
  });

  it("derives BBO, depth, quote metrics, and chart labels for the view", () => {
    const trade = {
      symbol: "AAPL",
      timestamp: "2026-05-08T15:00:00.000Z",
      price: 188.07,
      size: 100,
      aggressor: "Sell",
      sequenceNumber: 1,
      streamId: null,
      venue: "NASDAQ"
    };

    const vm = buildLiveQuotesMarketViewModel({
      activeSymbol: "AAPL",
      quote: { data: quoteFixture, error: null },
      trades: { data: { ...tradesFixture, trades: [trade] }, error: null },
      orderbook: { data: orderbookFixture, error: null },
      refreshing: false,
      tradeTableLimit: 25
    });

    expect(vm.bboPanels).toEqual([
      expect.objectContaining({
        id: "bid",
        priceLabel: "188.05",
        sizeLabel: "200 reported units",
        seedSide: "Sell",
        seedLabel: "Sell AAPL at bid 188.05"
      }),
      expect.objectContaining({
        id: "ask",
        priceLabel: "188.07",
        sizeLabel: "150 reported units",
        seedSide: "Buy",
        seedLabel: "Buy AAPL at ask 188.07"
      })
    ]);
    expect(vm.quoteMetrics.map((metric) => [metric.label, metric.value])).toEqual([
      ["Mid", "188.06"],
      ["Spread", "0.02"],
      ["Sequence", "42"],
      ["Stream", "stream-1"]
    ]);
    expect(vm.depthLadder.bids[0]).toMatchObject({
      side: "bid",
      priceLabel: "188.05",
      sizeLabel: "200",
      barWidth: "100%",
      seedLabel: "Sell AAPL at 188.05",
      selectLabel: "Inspect AAPL bid level 1 at 188.05; Sell AAPL at 188.05",
      detailPanelId: "live-quotes-depth-level-detail",
      expanded: true
    });
    expect(vm.depthLadder.selectedDetail).toMatchObject({
      title: "Bid level 1 @ 188.05",
      statusLabel: "Bid",
      ariaLabel: "Bid level 1 detail",
      fields: expect.arrayContaining([
        { label: "Venue", value: "NASDAQ" },
        { label: "Sequence", value: "42" },
        { label: "Timestamp", value: "May 8, 2026, 15:00:00.000 UTC" }
      ])
    });
    expect(vm.tradeDisplayRows[0]).toMatchObject({
      aggressorLabel: "Sell",
      aggressorTone: "negative",
      timeLabel: "May 8, 2026, 15:00:00.000 UTC"
    });
    expect(vm.priceChart).toMatchObject({
      title: "AAPL prints over 1s",
      lastPriceLabel: "188.07",
      changeLabel: "0.00 (0.00%)",
      changeTone: "default",
      strokeToken: "var(--chart-bench)",
      statusMessage: null
    });
    expect(vm.priceChart.sparkline).toMatchObject({
      viewBox: "0 0 800 180",
      strokeToken: "var(--chart-bench)",
      highLabel: "188.07",
      lowLabel: "188.07",
      ariaLabel: "Recent AAPL trade prices, ranging from 188.07 to 188.07."
    });
    expect(vm.priceChart.sparkline?.points).toMatch(/^\d+\.\d{2},\d+\.\d{2}$/);
    expect(vm.sessionStats).toMatchObject({
      ariaLabel: "AAPL session statistics",
      changeLabel: "+1.06 (+0.57%)",
      changeTone: "positive",
      stats: expect.arrayContaining([
        { id: "open", label: "Open", value: "187.00" },
        { id: "volume", label: "Volume", value: "1.25M" }
      ])
    });
  });

  it("keeps sparkline projection in the view model and returns null without chartable prints", () => {
    const empty = computeIntradayMetrics([]);

    expect(buildPriceSparklineViewModel(empty, "var(--chart-bench)", "Empty chart")).toBeNull();

    const metrics = computeIntradayMetrics([
      {
        symbol: "MSFT",
        timestamp: "2026-05-08T15:01:00.000Z",
        price: 421.5,
        size: 20,
        aggressor: "Buy",
        sequenceNumber: 2,
        streamId: null,
        venue: "NYSE"
      },
      {
        symbol: "MSFT",
        timestamp: "2026-05-08T15:00:00.000Z",
        price: 420,
        size: 10,
        aggressor: "Sell",
        sequenceNumber: 1,
        streamId: null,
        venue: "NYSE"
      }
    ]);

    expect(buildPriceSparklineViewModel(metrics, "var(--chart-up)", "MSFT chart")).toMatchObject({
      viewBox: "0 0 800 180",
      guideStartX: "8.00",
      guideEndX: "792.00",
      labelX: "792.00",
      highLabel: "421.50",
      lowLabel: "420.00",
      strokeToken: "var(--chart-up)",
      ariaLabel: "MSFT chart"
    });
  });

  it("keeps stale market data usable while surfacing refresh errors", () => {
    const vm = buildLiveQuotesMarketViewModel({
      activeSymbol: "AAPL",
      quote: { data: quoteFixture, error: "quote feed offline" },
      trades: { data: tradesWithPrintsFixture, error: "trade tape offline" },
      orderbook: { data: orderbookFixture, error: "depth feed offline" },
      refreshing: false,
      tradeTableLimit: 25
    });

    expect(vm.quoteState).toMatchObject({
      status: "warning",
      role: "alert",
      message: "quote feed offline",
      showData: true
    });
    expect(vm.orderbookState).toMatchObject({
      status: "warning",
      role: "alert",
      message: "depth feed offline",
      showData: true
    });
    expect(vm.tradesState).toMatchObject({
      status: "warning",
      role: "alert",
      message: "trade tape offline",
      showData: true
    });
  });

  it("keeps selected depth-level detail in the market view model", () => {
    const selectDepthLevel = vi.fn();
    const vm = buildLiveQuotesMarketViewModel({
      activeSymbol: "AAPL",
      quote: { data: quoteFixture, error: null },
      trades: { data: tradesFixture, error: null },
      orderbook: { data: orderbookFixture, error: null },
      refreshing: false,
      selectedDepthLevelId: "ask-1",
      selectDepthLevel,
      tradeTableLimit: 25
    });

    expect(vm.depthLadder.selectedLevelId).toBe("ask-1");
    expect(vm.depthLadder.asks[0]).toMatchObject({
      id: "ask-1",
      expanded: true,
      tone: "negative",
      selectLabel: "Inspect AAPL ask level 1 at 188.07; Buy AAPL at 188.07"
    });
    expect(vm.depthLadder.bids[0]).toMatchObject({ id: "bid-1", expanded: false });
    expect(vm.depthLadder.selectedDetail).toMatchObject({
      title: "Ask level 1 @ 188.07",
      statusLabel: "Ask",
      statusBadgeVariant: "warning",
      description: "150 shares are visible at 188.07. Selecting this level seeds a buy limit ticket.",
      fields: expect.arrayContaining([
        { label: "Price", value: "188.07" },
        { label: "Size", value: "150" },
        { label: "Mid", value: "188.06" }
      ])
    });
    vm.depthLadder.selectLevel("bid-1");
    expect(selectDepthLevel).toHaveBeenCalledWith("bid-1");
  });
});

describe("buildLiveQuoteSymbolLookupViewModel", () => {
  it("normalizes symbol input and exposes a route-ready command", () => {
    const vm = buildLiveQuoteSymbolLookupViewModel({
      inputValue: " msft ",
      activeSymbol: "AAPL",
      submittedEmpty: false
    });

    expect(vm.normalizedSymbol).toBe("MSFT");
    expect(vm.command).toMatchObject({
      disabled: false,
      disabledReason: null,
      ariaLabel: "View live quote for MSFT"
    });
    expect(vm.status).toMatchObject({
      role: "status",
      message: "Ready to load MSFT."
    });
  });

  it("models empty symbol input as a disabled lookup command", () => {
    const vm = buildLiveQuoteSymbolLookupViewModel({
      inputValue: " ",
      activeSymbol: null,
      submittedEmpty: true
    });

    expect(vm.normalizedSymbol).toBe("");
    expect(vm.inputInvalid).toBe(true);
    expect(vm.command).toMatchObject({
      disabled: true,
      disabledReason: "Enter a symbol before loading live market data."
    });
    expect(vm.status).toMatchObject({
      role: "alert",
      message: "Enter a symbol before loading live market data."
    });
  });
});

describe("buildLiveQuoteRefreshCommand", () => {
  it("hides refresh until a symbol is active and disables during refresh", () => {
    expect(buildLiveQuoteRefreshCommand(null, false)).toBeNull();
    expect(buildLiveQuoteRefreshCommand("AAPL", false)).toMatchObject({
      label: "Fetch latest",
      ariaLabel: "Fetch latest live data for AAPL",
      disabled: false,
      disabledReason: null,
      busy: false
    });
    expect(buildLiveQuoteRefreshCommand("AAPL", true)).toMatchObject({
      label: "Fetching",
      ariaLabel: "Fetching latest live data for AAPL",
      disabled: true,
      disabledReason: "Live market data is already being fetched.",
      busy: true
    });
  });
});

describe("LiveQuotesScreen quick trade", () => {
  beforeEach(() => {
    vi.spyOn(executionApi, "previewExecutionOrder").mockImplementation(async request => serverPreview({
      impact: { ...serverPreview().impact!, symbol: request.symbol, side: request.side, orderType: request.type,
        quantity: String(request.quantity), estimatedNotional: "18807.00" }
    }));
    vi.spyOn(api, "getLiveQuote").mockResolvedValue(quoteFixture);
    vi.spyOn(api, "getLiveTrades").mockResolvedValue(tradesFixture);
    vi.spyOn(api, "getLiveOrderbook").mockResolvedValue(orderbookFixture);
    vi.spyOn(api, "getLiveQuotesSnapshot").mockResolvedValue({
      timestamp: quoteFixture.timestamp,
      count: 1,
      quotes: [
        {
          symbol: "AAPL",
          timestamp: quoteFixture.quote.timestamp,
          bidPrice: quoteFixture.quote.bidPrice,
          bidSize: quoteFixture.quote.bidSize,
          askPrice: quoteFixture.quote.askPrice,
          askSize: quoteFixture.quote.askSize,
          midPrice: quoteFixture.quote.midPrice,
          spread: quoteFixture.quote.spread,
          lastPrice: quoteFixture.quote.session.last,
          lastSize: null,
          lastTradeTimestamp: quoteFixture.quote.session.lastTradeAt,
          sequenceNumber: quoteFixture.quote.sequenceNumber,
          streamId: quoteFixture.quote.streamId,
          venue: quoteFixture.quote.venue,
          session: quoteFixture.quote.session
        }
      ]
    });
    vi.spyOn(api, "getHistoricalBars").mockResolvedValue({
      success: true,
      message: null,
      symbol: "AAPL",
      intervalMinutes: 5,
      from: null,
      to: null,
      totalBars: 0,
      filesProcessed: 0,
      totalFiles: 0,
      queryTimeMs: 0,
      bars: [],
      sources: []
    });
  });

  afterEach(() => {
    vi.restoreAllMocks();
  });

  it("shows freshness chips for the market panels and quote matrix after data loads", async () => {
    renderWithRouter(<LiveQuotesScreen fundAccountId={FUND_ACCOUNT_ID} />, { initialEntries: ["/data/quotes?symbol=AAPL"] });

    await waitForAsyncEffects();

    expect(screen.getByLabelText(/Market panels updated/)).toBeInTheDocument();
    expect(screen.getByLabelText(/Quote matrix updated/)).toBeInTheDocument();
    expect(screen.getByRole("columnheader", { name: "Quote age" })).toBeInTheDocument();
    expect(screen.queryByRole("columnheader", { name: "Latency" })).not.toBeInTheDocument();
  });

  it("opens the exact trade print from the chart even when it falls outside the tape table limit", async () => {
    const user = userEvent.setup();
    const trades = Array.from({ length: 30 }, (_, index) => ({
      ...tradesWithPrintsFixture.trades[0],
      timestamp: new Date(Date.UTC(2026, 4, 8, 15, 0, 30 - index)).toISOString(),
      sequenceNumber: 30 - index,
      price: 188 + index / 100
    }));
    vi.mocked(api.getLiveTrades).mockResolvedValue({ ...tradesFixture, trades, count: trades.length });
    renderWithRouter(<LiveQuotesScreen fundAccountId={FUND_ACCOUNT_ID} />, { initialEntries: ["/data/quotes?symbol=AAPL"] });

    const chart = await screen.findByRole("group", { name: /Recent AAPL trade prices/ });
    const oldest = within(chart).getByRole("button", { name: /^AAPL print 1\./ });
    await user.hover(oldest);
    const table = screen.getByRole("table", { name: "Recent trade prices chart data" });
    expect(table).toHaveTextContent("188.29");
    await user.click(screen.getByRole("link", { name: "Open trade print 1" }));
    const detail = screen.getByRole("region", { name: "AAPL trade 1 detail" });
    expect(detail).toHaveTextContent("188.29");
    expect(detail).toHaveTextContent("15:00:01.000 UTC");
  });

  it("seeds a buy ticket at the ask price when ask is clicked and submits", async () => {
    const submitSpy = vi.spyOn(api, "submitOrder").mockResolvedValue({
      success: true,
      orderId: "ORD-1",
      reason: null
    });

    const user = userEvent.setup();
    renderWithRouter(<LiveQuotesScreen fundAccountId={FUND_ACCOUNT_ID} />, { initialEntries: ["/data/quotes?symbol=AAPL"] });

    await waitForAsyncEffects();

    const ask = await screen.findByRole("button", { name: /Buy AAPL at ask/i });
    await user.click(ask);

    expect(screen.getByText("Seeded buy AAPL limit ticket at 188.07. Enter quantity, then acknowledge before submitting.")).toBeInTheDocument();

    const sideSelect = screen.getByLabelText("Order side") as HTMLSelectElement;
    expect(sideSelect.value).toBe("Buy");

    const priceInput = screen.getByLabelText("Limit price") as HTMLInputElement;
    expect(priceInput.value).toBe("188.07");

    await user.type(screen.getByLabelText("Order quantity in shares"), "100");
    const submitButton = screen.getByRole("button", { name: /Submit buy order for AAPL/i });
    expect(submitButton).toBeDisabled();
    await waitFor(() => expect(submitButton).toHaveAttribute("title", "Write the reason for this order. It is recorded with the order."));
    const consequence = screen.getByTestId("quick-ticket-consequence");
    expect(consequence).toHaveTextContent("Preview checks passed. Submission will recheck the order.");
    expect(within(consequence).getByText("$18,807.00")).toBeInTheDocument();
    await waitFor(() => expect(screen.getByRole("checkbox", { name: /I reviewed this order ticket/i })).toBeEnabled());
    await user.type(screen.getByLabelText("Reason for this order"), "desk rebalance");
    await user.click(screen.getByRole("checkbox", { name: /I reviewed this order ticket/i }));

    await user.click(submitButton);

    await waitFor(() => expect(submitSpy).toHaveBeenCalledTimes(1));
    expect(submitSpy.mock.calls[0]?.[0]).toEqual({
      symbol: "AAPL",
      side: "Buy",
      type: "Limit",
      quantity: "100",
      limitPrice: "188.07",
      ...submittedWithReason
    });

    expect(await screen.findByText(/Order ORD-1 accepted/i)).toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Open Trading readiness after order ORD-1 was accepted" })).toHaveAttribute(
      "href",
      "/trading/readiness"
    );
  });

  it("surfaces server-side rejection reason", async () => {
    vi.spyOn(api, "submitOrder").mockResolvedValue({
      success: false,
      orderId: null,
      reason: "Insufficient buying power"
    });

    const user = userEvent.setup();
    renderWithRouter(<LiveQuotesScreen fundAccountId={FUND_ACCOUNT_ID} />, { initialEntries: ["/data/quotes?symbol=AAPL"] });

    await waitForAsyncEffects();

    await user.click(await screen.findByRole("button", { name: /Sell AAPL at bid/i }));
    await user.type(screen.getByLabelText("Order quantity in shares"), "10");
    await waitFor(() => expect(screen.getByRole("checkbox", { name: /I reviewed this order ticket/i })).toBeEnabled());
    await user.type(screen.getByLabelText("Reason for this order"), "desk rebalance");
    await user.click(screen.getByRole("checkbox", { name: /I reviewed this order ticket/i }));
    await user.click(screen.getByRole("button", { name: /Submit sell order for AAPL/i }));

    expect(await screen.findByText(/Insufficient buying power/i)).toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Open Trading readiness after AAPL order submission failed" })).toHaveAttribute(
      "href",
      "/trading/readiness"
    );
  });

  it("renders structured backend details when order submission throws", async () => {
    vi.spyOn(api, "submitOrder").mockRejectedValue(new ApiError({
      path: "/api/orders",
      status: 503,
      title: "Execution service unavailable",
      detail: "Order router is offline.",
      validationIssues: [
        {
          field: "routing",
          label: "routing",
          messages: ["Reconnect the execution provider before retrying this order."]
        }
      ]
    }));

    const user = userEvent.setup();
    renderWithRouter(<LiveQuotesScreen fundAccountId={FUND_ACCOUNT_ID} />, { initialEntries: ["/data/quotes?symbol=AAPL"] });

    await waitForAsyncEffects();

    await user.click(await screen.findByRole("button", { name: /Buy AAPL at ask/i }));
    await user.type(screen.getByLabelText("Order quantity in shares"), "10");
    await waitFor(() => expect(screen.getByRole("checkbox", { name: /I reviewed this order ticket/i })).toBeEnabled());
    await user.type(screen.getByLabelText("Reason for this order"), "desk rebalance");
    await user.click(screen.getByRole("checkbox", { name: /I reviewed this order ticket/i }));
    await user.click(screen.getByRole("button", { name: /Submit buy order for AAPL/i }));

    const alert = await screen.findByRole("alert");
    expect(alert).toHaveTextContent("Order router is offline.");
    expect(within(alert).getByText("Meridian service returned 503. Open diagnostics for technical details.")).toBeInTheDocument();
    expect(within(alert).getByText("Execution service unavailable")).toBeInTheDocument();
    expect(within(alert).getByText("routing: Reconnect the execution provider before retrying this order.")).toBeInTheDocument();
  });

  it("confirms seeded quick-ticket state and escalates invalid edited fields", async () => {
    const submitSpy = vi.spyOn(api, "submitOrder");

    const user = userEvent.setup();
    renderWithRouter(<LiveQuotesScreen fundAccountId={FUND_ACCOUNT_ID} />, { initialEntries: ["/data/quotes?symbol=AAPL"] });

    await waitForAsyncEffects();

    await user.click(await screen.findByRole("button", { name: /Buy AAPL at ask/i }));
    const submitButton = screen.getByRole("button", { name: /Submit buy order for AAPL/i });

    expect(submitButton).toBeDisabled();
    expect(submitButton).toHaveAttribute("title", "Enter a quantity greater than zero.");
    expect(screen.getByText("Seeded buy AAPL limit ticket at 188.07. Enter quantity, then acknowledge before submitting.")).toBeInTheDocument();
    expect(screen.getByText("Enter a quantity greater than zero.")).toBeInTheDocument();

    const quantityInput = screen.getByLabelText("Order quantity in shares");
    await user.type(quantityInput, "0");

    expect(quantityInput).toHaveAttribute("aria-invalid", "true");
    expect(submitSpy).not.toHaveBeenCalled();
    expect(screen.getAllByText("Enter a quantity greater than zero.").length).toBeGreaterThan(0);
  });

  it("syncs the active symbol when the symbol query parameter changes", async () => {
    const user = userEvent.setup();

    function Harness() {
      const navigate = useNavigate();
      return (
        <>
          <button type="button" onClick={() => navigate("/data/quotes?symbol=MSFT")}>Route to MSFT</button>
          <LiveQuotesScreen />
        </>
      );
    }

    renderWithRouter(<Harness />, { initialEntries: ["/data/quotes?symbol=AAPL"] });

    await waitFor(() => expect(api.getLiveQuote).toHaveBeenCalledWith("AAPL", expect.objectContaining({ signal: expect.any(Object) })));

    await user.click(screen.getByRole("button", { name: "Route to MSFT" }));

    await waitFor(() => expect(api.getLiveQuote).toHaveBeenCalledWith("MSFT", expect.objectContaining({ signal: expect.any(Object) })));
    expect(screen.getByDisplayValue("MSFT")).toBeInTheDocument();
  });

  it("disables empty symbol lookup and describes the required input", () => {
    vi.spyOn(api, "getSymbols").mockResolvedValue([]);
    renderWithRouter(<LiveQuotesScreen fundAccountId={FUND_ACCOUNT_ID} />, { initialEntries: ["/data/quotes"] });

    const submitButton = screen.getByRole("button", { name: "View live quote" });
    expect(submitButton).toBeDisabled();
    expect(submitButton).toHaveAttribute("title", "Enter a symbol before loading live market data.");
    expect(screen.getByText("Enter a symbol to load live BBO, recent trades, and L2 depth.")).toBeInTheDocument();
    // One explanation and one next step: no "No symbols" repeated across the strip, matrix and table.
    expect(screen.getByText("Start a quote list")).toBeInTheDocument();
    expect(screen.getAllByRole("button", { name: "Add starter symbols" })).toHaveLength(1);
    expect(screen.getByRole("link", { name: "Import symbols from watchlist" })).toHaveAttribute("href", "/data/quotes?view=watchlist");
    expect(screen.queryByText(/No symbols/)).not.toBeInTheDocument();
    expect(screen.queryByRole("treegrid", { name: "Live quote matrix" })).not.toBeInTheDocument();
    expect(screen.queryByRole("heading", { name: "Selected symbol detail" })).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Open replay workflow" })).not.toBeInTheDocument();
    expect(api.getLiveQuote).not.toHaveBeenCalled();
  });

  it("starts an empty quote list from the watchlist, skipping archived symbols", async () => {
    const getSymbols = vi.spyOn(api, "getSymbols").mockResolvedValue([
      { symbol: "MSFT", status: "Active" }, { symbol: "OLD", status: "Archived" }, { symbol: "NVDA", status: "Monitored" }
    ] as never);
    vi.spyOn(api, "getLiveQuote").mockResolvedValue(quoteFixture);
    vi.spyOn(api, "getLiveTrades").mockResolvedValue(tradesFixture);
    vi.spyOn(api, "getLiveOrderbook").mockResolvedValue(orderbookFixture);
    renderWithRouter(<LiveQuotesScreen fundAccountId={FUND_ACCOUNT_ID} />, { initialEntries: ["/data/quotes"] });
    expect(await screen.findByDisplayValue("MSFT, NVDA")).toBeInTheDocument();
    await waitForAsyncEffects();
    expect(screen.getByDisplayValue("MSFT, NVDA")).toBeInTheDocument();
    // Read once per screen (StrictMode re-issues an aborted first read).
    expect(getSymbols).toHaveBeenCalled();
    expect(screen.queryByText("Start a quote list")).not.toBeInTheDocument();
  });

  it("does not claim a connection is healthy when no symbols are subscribed", () => {
    vi.spyOn(api, "getSymbols").mockResolvedValue([]);
    renderWithRouter(<LiveQuotesScreen fundAccountId={FUND_ACCOUNT_ID} />, { initialEntries: ["/data/quotes"] });
    const strip = screen.getByLabelText("Market status strip");
    expect(strip).toHaveTextContent("Connection: Connected · no symbols subscribed");
    expect(strip).not.toHaveTextContent("Coverage");
    expect(strip).toHaveTextContent("Market panels:");
    expect(strip).toHaveTextContent("Quote matrix:");
    expect(screen.getByRole("heading", { name: /Live quotes/ })).toBeInTheDocument();
  });

  it("has no basic accessibility violations in the no-symbol state", async () => {
    vi.spyOn(api, "getSymbols").mockResolvedValue([]);
    const { container } = renderWithRouter(<LiveQuotesScreen fundAccountId={FUND_ACCOUNT_ID} />, { initialEntries: ["/data/quotes"] });

    const results = await axe(container);
    expect(results.violations).toHaveLength(0);
  });

  it("renders loading states while initial market data is pending", async () => {
    const quote = deferred<typeof quoteFixture>();
    const trades = deferred<typeof tradesFixture>();
    const orderbook = deferred<typeof orderbookFixture>();

    vi.spyOn(api, "getLiveQuote").mockReturnValue(quote.promise);
    vi.spyOn(api, "getLiveTrades").mockReturnValue(trades.promise);
    vi.spyOn(api, "getLiveOrderbook").mockReturnValue(orderbook.promise);

    renderWithRouter(<LiveQuotesScreen fundAccountId={FUND_ACCOUNT_ID} />, { initialEntries: ["/data/quotes?symbol=AAPL"] });

    await waitFor(() => expect(api.getLiveQuote).toHaveBeenCalledWith("AAPL", expect.objectContaining({ signal: expect.any(Object) })));

    expect(screen.getByText(/Loading quote data for AAPL/i)).toBeInTheDocument();
    expect(screen.getByText(/Loading depth for AAPL/i)).toBeInTheDocument();
    expect(screen.getByText(/Loading recent trades for AAPL/i)).toBeInTheDocument();

    await act(async () => {
      quote.resolve(quoteFixture);
      trades.resolve(tradesFixture);
      orderbook.resolve(orderbookFixture);
      await Promise.resolve();
    });
  });

  it("renders the session-stat banner from VM-owned labels and ARIA copy", async () => {
    renderWithRouter(<LiveQuotesScreen fundAccountId={FUND_ACCOUNT_ID} />, { initialEntries: ["/data/quotes?symbol=AAPL"] });

    const sessionRegion = await screen.findByRole("region", { name: "AAPL session statistics" });

    expect(sessionRegion).toHaveAttribute("aria-describedby", "live-quotes-session-stats-description");
    expect(within(sessionRegion).getByLabelText("Session change +1.06 (+0.57%)")).toHaveTextContent("+1.06 (+0.57%)");
    expect(within(sessionRegion).getByText("Session 2026-05-08")).toBeInTheDocument();
    expect(within(sessionRegion).getByText("Open")).toBeInTheDocument();
    expect(within(sessionRegion).getByText("187.00")).toBeInTheDocument();
    expect(within(sessionRegion).getByText("Volume")).toBeInTheDocument();
    expect(within(sessionRegion).getByText("1.25M")).toBeInTheDocument();
  });

  it("keeps the last market snapshot visible when a manual refresh fails", async () => {
    vi.spyOn(window, "setInterval").mockReturnValue(0 as unknown as ReturnType<typeof setInterval>);
    vi.mocked(api.getLiveQuote)
      .mockResolvedValueOnce(quoteFixture)
      .mockRejectedValueOnce(new Error("quote feed offline"));
    vi.mocked(api.getLiveTrades)
      .mockResolvedValueOnce(tradesWithPrintsFixture)
      .mockRejectedValueOnce(new Error("trade tape offline"));
    vi.mocked(api.getLiveOrderbook)
      .mockResolvedValueOnce(orderbookFixture)
      .mockRejectedValueOnce(new Error("depth feed offline"));

    const user = userEvent.setup();
    renderWithRouter(<LiveQuotesScreen fundAccountId={FUND_ACCOUNT_ID} />, { initialEntries: ["/data/quotes?symbol=AAPL"] });

    expect(await screen.findByRole("button", { name: /Buy AAPL at ask 188\.07/i })).toBeInTheDocument();
    expect(screen.getByRole("button", { name: /Sell AAPL at 188\.05/i })).toBeInTheDocument();

    expect(screen.queryByRole("button", { name: /^Refresh/ })).not.toBeInTheDocument();
    await user.click(screen.getByRole("button", { name: "Fetch latest live data for AAPL" }));

    expect(await screen.findByText("quote feed offline")).toBeInTheDocument();
    expect(screen.getByText("trade tape offline")).toBeInTheDocument();
    expect(screen.getByText("depth feed offline")).toBeInTheDocument();
    expect(screen.getByRole("button", { name: /Buy AAPL at ask 188\.07/i })).toBeInTheDocument();
    expect(screen.getByRole("button", { name: /Sell AAPL at 188\.05/i })).toBeInTheDocument();
    expect(screen.getAllByText("188.06").length).toBeGreaterThan(0);
  });

  it("renders recent trades as selectable rows with a linked detail inspector", async () => {
    vi.spyOn(api, "getLiveTrades").mockResolvedValue(tradesWithTwoPrintsFixture);

    const user = userEvent.setup();
    renderWithRouter(<LiveQuotesScreen fundAccountId={FUND_ACCOUNT_ID} />, { initialEntries: ["/data/quotes?symbol=AAPL"] });

    const firstTrade = await screen.findByRole("row", { name: /Inspect AAPL trade 11 at 188\.08/i });
    const secondTrade = await screen.findByRole("row", { name: /Inspect AAPL trade 10 at 188\.06/i });

    expect(firstTrade).toHaveAttribute("aria-controls", "live-quotes-trade-detail");
    expect(firstTrade).toHaveAttribute("aria-expanded", "true");
    expect(screen.getByRole("region", { name: "AAPL trade 11 detail" })).toBeInTheDocument();
    expect(within(screen.getByRole("region", { name: "AAPL trade 11 detail" })).getByText("AAPL print 11")).toBeInTheDocument();

    await user.click(secondTrade);

    expect(secondTrade).toHaveAttribute("aria-expanded", "true");
    expect(firstTrade).toHaveAttribute("aria-expanded", "false");
    expect(screen.getByRole("region", { name: "AAPL trade 10 detail" })).toBeInTheDocument();
    expect(screen.getByText("AAPL print 10")).toBeInTheDocument();
  });

  it("links order book levels to a persistent selected-depth detail panel", async () => {
    const user = userEvent.setup();
    renderWithRouter(<LiveQuotesScreen fundAccountId={FUND_ACCOUNT_ID} />, { initialEntries: ["/data/quotes?symbol=AAPL"] });

    const bidLevel = await screen.findByRole("button", {
      name: "Inspect AAPL bid level 1 at 188.05; Sell AAPL at 188.05"
    });
    const askLevel = await screen.findByRole("button", {
      name: "Inspect AAPL ask level 1 at 188.07; Buy AAPL at 188.07"
    });

    // The depth chart carries its own name and description: a single image (no wrapping
    // role="img" around it), described by what it plots and where the levels are listed.
    const depthCharts = screen.getAllByRole("img", { name: /depth profile/ });
    expect(depthCharts).toHaveLength(1);
    expect(depthCharts[0]).toHaveAccessibleName("Order-book depth profile for AAPL");
    const depthGroup = screen.getByRole("group", { name: "Order-book depth profile for AAPL" });
    expect(depthGroup).toContainElement(depthCharts[0]);
    expect(depthCharts[0]).not.toContainElement(within(depthGroup).getByRole("button", { name: /mid-price marker/ }));
    expect(depthCharts[0].parentElement?.closest('[role="img"]')).toBeNull();
    expect(depthCharts[0]).toHaveAccessibleDescription(
      "Cumulative bid and ask size. The quantity coverage table identifies fully and partly used displayed levels."
    );

    expect(bidLevel).toHaveAttribute("aria-controls", "live-quotes-depth-level-detail");
    expect(bidLevel).toHaveAttribute("aria-expanded", "true");
    expect(askLevel).toHaveAttribute("aria-expanded", "false");
    expect(screen.getByRole("region", { name: "Bid level 1 detail" })).toBeInTheDocument();
    expect(screen.getByText("Bid level 1 @ 188.05")).toBeInTheDocument();

    await user.click(askLevel);

    expect(askLevel).toHaveAttribute("aria-expanded", "true");
    expect(bidLevel).toHaveAttribute("aria-expanded", "false");
    expect(screen.getByRole("region", { name: "Ask level 1 detail" })).toBeInTheDocument();
    expect(screen.getByText("Ask level 1 @ 188.07")).toBeInTheDocument();
    expect(screen.getByText("Seeded buy AAPL limit ticket at 188.07. Enter quantity, then acknowledge before submitting.")).toBeInTheDocument();
    expect((screen.getByLabelText("Limit price") as HTMLInputElement).value).toBe("188.07");
  });

  it("ignores stale quote responses after switching symbols", async () => {
    const aaplQuote = deferred<typeof quoteFixture>();
    const aaplTrades = deferred<typeof tradesFixture>();
    const aaplOrderbook = deferred<typeof orderbookFixture>();
    const msftQuote = deferred<typeof msftQuoteFixture>();
    const msftTrades = deferred<typeof msftTradesFixture>();
    const msftOrderbook = deferred<typeof msftOrderbookFixture>();
    const quoteSignals: AbortSignal[] = [];
    const tradeSignals: AbortSignal[] = [];
    const orderbookSignals: AbortSignal[] = [];

    vi.spyOn(api, "getLiveQuote").mockImplementation((symbol, options) => {
      quoteSignals.push(options?.signal as AbortSignal);
      return symbol === "AAPL" ? aaplQuote.promise : msftQuote.promise;
    });
    vi.spyOn(api, "getLiveTrades").mockImplementation((symbol, _limit, options) => {
      tradeSignals.push(options?.signal as AbortSignal);
      return symbol === "AAPL" ? aaplTrades.promise : msftTrades.promise;
    });
    vi.spyOn(api, "getLiveOrderbook").mockImplementation((symbol, _depth, options) => {
      orderbookSignals.push(options?.signal as AbortSignal);
      return symbol === "AAPL" ? aaplOrderbook.promise : msftOrderbook.promise;
    });

    const user = userEvent.setup();
    renderWithRouter(<LiveQuotesScreen fundAccountId={FUND_ACCOUNT_ID} />, { initialEntries: ["/data/quotes?symbol=AAPL"] });

    await waitFor(() => expect(api.getLiveQuote).toHaveBeenCalledWith("AAPL", expect.objectContaining({ signal: expect.any(Object) })));
    expect(quoteSignals[0]?.aborted).toBe(false);

    await user.clear(screen.getByLabelText("Symbol"));
    await user.type(screen.getByLabelText("Symbol"), "MSFT");
    await user.click(screen.getByRole("button", { name: /View live quote for MSFT/i }));

    await waitFor(() => expect(api.getLiveQuote).toHaveBeenCalledWith("MSFT", expect.objectContaining({ signal: expect.any(Object) })));
    expect(quoteSignals[0]?.aborted).toBe(true);
    expect(tradeSignals[0]?.aborted).toBe(true);
    expect(orderbookSignals[0]?.aborted).toBe(true);
    expect(quoteSignals.at(-1)?.aborted).toBe(false);

    await act(async () => {
      msftQuote.resolve(msftQuoteFixture);
      msftTrades.resolve(msftTradesFixture);
      msftOrderbook.resolve(msftOrderbookFixture);
      await Promise.resolve();
    });

    expect(await screen.findByRole("button", { name: /Buy MSFT at ask 421\.20/i })).toBeInTheDocument();

    await act(async () => {
      aaplQuote.resolve(quoteFixture);
      aaplTrades.resolve(tradesFixture);
      aaplOrderbook.resolve(orderbookFixture);
      await Promise.resolve();
    });

    expect(screen.getByRole("button", { name: /Buy MSFT at ask 421\.20/i })).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /Buy MSFT at ask 188\.07/i })).not.toBeInTheDocument();
  });

  it("clears the limit-price requirement when switching to a market order", async () => {
    const submitSpy = vi.spyOn(api, "submitOrder").mockResolvedValue({
      success: true,
      orderId: "ORD-2",
      reason: null
    });

    const user = userEvent.setup();
    renderWithRouter(<LiveQuotesScreen fundAccountId={FUND_ACCOUNT_ID} />, { initialEntries: ["/data/quotes?symbol=AAPL"] });

    await waitForAsyncEffects();

    await user.click(await screen.findByRole("button", { name: /Buy AAPL at ask/i }));
    const typeSelect = screen.getByLabelText("Order type");
    await user.selectOptions(typeSelect, "Market");

    const priceInput = screen.getByLabelText("Market order price") as HTMLInputElement;
    expect(priceInput.disabled).toBe(true);

    await user.type(screen.getByLabelText("Order quantity in shares"), "5");
    await waitFor(() => expect(screen.getByRole("checkbox", { name: /I reviewed this order ticket/i })).toBeEnabled());
    await user.type(screen.getByLabelText("Reason for this order"), "desk rebalance");
    await user.click(screen.getByRole("checkbox", { name: /I reviewed this order ticket/i }));

    await user.click(screen.getByRole("button", { name: /Submit buy order for AAPL/i }));

    await waitFor(() => expect(submitSpy).toHaveBeenCalled());
    expect(submitSpy.mock.calls[0]?.[0]).toEqual({
      symbol: "AAPL",
      side: "Buy",
      type: "Market",
      quantity: "5",
      ...submittedWithReason
    });
  });
});

afterEach(() => {
  // Avoid open intervals leaking into subsequent test files.
  act(() => {
    vi.useRealTimers();
  });
});
