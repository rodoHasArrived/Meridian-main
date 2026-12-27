import { describe, expect, it } from "vitest";
import { buildRouteFocusState } from "@/app-shell.route-focus";
import { EMPTY_SCENARIO_FORM, parseScenarioForm, readScenarioForm, scenarioHrefForOrder, writeScenarioForm } from "@/screens/portfolio-scenario.form";

describe("scenario inputs", () => {
  it("reads numbers, symbol moves and trades with their signs", () => {
    const parsed = parseScenarioForm({ price: "-25", volatility: "+15.5", days: "10", rate: "-50", optionRate: "4.25", dividendYield: "1.5", lossLimit: "20", symbols: "aapl -40%, MSFT 5", trades: "SPY270618P00500000 2; AAPL -50" });
    expect(parsed).toEqual({ ok: true, request: {
      priceChangePercent: -25, volatilityChangePoints: 15.5, daysLater: 10, rateChangeBasisPoints: -50, optionRatePercent: 4.25, optionDividendYieldPercent: 1.5, lossLimitPercent: 20,
      symbolMoves: [{ symbol: "AAPL", priceChangePercent: -40 }, { symbol: "MSFT", priceChangePercent: 5 }],
      trades: [{ symbol: "SPY270618P00500000", quantity: 2 }, { symbol: "AAPL", quantity: -50 }] } });
  });

  it("sends no loss to look for when it is empty", () => {
    const parsed = parseScenarioForm(EMPTY_SCENARIO_FORM);
    expect(parsed.ok && parsed.request.lossLimitPercent).toBeNull();
  });

  it("names every input it cannot read instead of taking it as zero", () => {
    const parsed = parseScenarioForm({ ...EMPTY_SCENARIO_FORM, price: "", days: "-1", rate: "1e3", symbols: "AAPL, MSFT 1, msft 2", trades: "XOM 5%" });
    expect(parsed.ok === false && parsed.problems).toEqual([
      "Enter a number for the price change.",
      "Enter whole days, zero or more.",
      "Enter a number for the interest rate change.",
      "\"AAPL\" is not a price change. Write a symbol and a percentage, such as AAPL -40.",
      "MSFT has more than one price change. Keep one.",
      "\"XOM 5%\" is not a trade. Write a symbol and a quantity, such as AAPL -50."
    ]);
  });

  it("survives a round trip through the address and leaves other keys alone", () => {
    const form = { ...EMPTY_SCENARIO_FORM, price: "-35", lossLimit: "15", symbols: "AAPL -40" };
    const written = writeScenarioForm(new URLSearchParams("fundAccountId=abc&lossSessions=60&scenarioTrades=OLD 1"), form);
    expect(readScenarioForm(new URLSearchParams(written.toString()))).toEqual(form);
    expect(written.get("fundAccountId")).toBe("abc");
    expect(written.get("lossSessions")).toBe("60");
    expect(written.has("scenarioTrades")).toBe(false);
    expect(readScenarioForm(new URLSearchParams("fundAccountId=abc&lossSessions=60"))).toBeNull();
  });

  it("turns a draft order, an option included, into a trade to try", () => {
    const url = new URL(scenarioHrefForOrder({ symbol: "spy270618p00500000", side: "Buy", quantity: "2", fundAccountId: "abc" })!, "http://host");
    expect(url.hash).toBe("#portfolio-scenario");
    expect(url.searchParams.get("fundAccountId")).toBe("abc");
    expect(url.searchParams.get("scenarioTrades")).toBe("SPY270618P00500000 2");
    expect(scenarioHrefForOrder({ symbol: "AAPL", side: "Buy", quantity: "" })).toBeNull();
  });

  it("does not count as navigation, so running it keeps keyboard focus where it was", () => {
    expect(buildRouteFocusState("/portfolio", "?fundAccountId=abc&scenarioPrice=-30", "").routeKey)
      .toBe(buildRouteFocusState("/portfolio", "?fundAccountId=abc", "").routeKey);
  });
});
