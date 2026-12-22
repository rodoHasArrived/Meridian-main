import { describe, expect, it } from "vitest";
import { buildRouteFocusState } from "@/app-shell.route-focus";
import {
  EMPTY_LOSS_STUDY_FORM,
  lossStudyHrefForOrder,
  parseLossStudyForm,
  readLossStudyForm,
  writeLossStudyForm
} from "@/screens/portfolio-loss-study.form";

describe("loss study inputs", () => {
  it("reads signed trades and refuses what it cannot read", () => {
    const parsed = parseLossStudyForm({ ...EMPTY_LOSS_STUDY_FORM, trades: "aapl -50, MSFT 20.5\nBRK.B +1" });
    expect(parsed).toEqual({ ok: true, request: { sessions: 250, confidence: 0.95, priceBasis: "adjusted", barSource: null,
      trades: [{ symbol: "AAPL", quantity: -50 }, { symbol: "MSFT", quantity: 20.5 }, { symbol: "BRK.B", quantity: 1 }] } });

    const refused = parseLossStudyForm({ ...EMPTY_LOSS_STUDY_FORM, trades: "AAPL, MSFT 0, XOM 5, xom 6" });
    expect(refused.ok).toBe(false);
    expect(refused.ok === false && refused.problems).toHaveLength(3);
  });

  it("survives a round trip through the address and leaves other keys alone", () => {
    const form = { sessions: "500", confidence: "0.99", priceBasis: "as-traded" as const, barSource: "polygon", trades: "AAPL -50" };
    const written = writeLossStudyForm(new URLSearchParams("fundAccountId=abc&lossTrades=OLD 1"), form);
    expect(written.get("fundAccountId")).toBe("abc");
    expect(readLossStudyForm(new URLSearchParams(written.toString()))).toEqual(form);
    expect(writeLossStudyForm(written, EMPTY_LOSS_STUDY_FORM).has("lossTrades")).toBe(false);
  });

  it("asks for nothing when the address names no study, and ignores values it does not offer", () => {
    expect(readLossStudyForm(new URLSearchParams("fundAccountId=abc"))).toBeNull();
    expect(readLossStudyForm(new URLSearchParams("lossSessions=7&lossConfidence=0.5&lossBasis=raw"))).toEqual(EMPTY_LOSS_STUDY_FORM);
  });

  it("turns a draft order into a trade with the right sign", () => {
    const sell = lossStudyHrefForOrder({ symbol: " aapl ", side: "Sell", quantity: "50", fundAccountId: "abc" })!;
    const url = new URL(sell, "http://host");
    expect(url.pathname).toBe("/portfolio");
    expect(url.hash).toBe("#portfolio-loss-study");
    expect(url.searchParams.get("fundAccountId")).toBe("abc");
    expect(url.searchParams.get("lossTrades")).toBe("AAPL -50");
    expect(new URL(lossStudyHrefForOrder({ symbol: "AAPL", side: "Buy", quantity: "1.5" })!, "http://host").searchParams.get("lossTrades")).toBe("AAPL 1.5");
  });

  it.each([
    ["", "Buy", "1"], ["AAPL", "Buy", ""], ["AAPL", "Buy", "0"], ["AAPL", "Buy", "x"], ["AAPL", "", "1"], ["AAPL270115C00200000", "Buy", "1"]
  ])("offers no study for an incomplete or option draft (%s %s %s)", (symbol, side, quantity) => {
    expect(lossStudyHrefForOrder({ symbol, side, quantity })).toBeNull();
  });

  it("does not count as navigation, so running a study keeps keyboard focus where it was", () => {
    const before = buildRouteFocusState("/portfolio", "?fundAccountId=abc", "");
    const after = buildRouteFocusState("/portfolio", "?fundAccountId=abc&lossSessions=500&lossTrades=AAPL+-5", "");
    expect(after.routeKey).toBe(before.routeKey);
  });
});
