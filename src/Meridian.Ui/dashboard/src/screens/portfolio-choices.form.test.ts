import { describe, expect, it } from "vitest";
import { CHOICES_QUERY_KEYS, EMPTY_CHOICES_FORM, EMPTY_CONDITION, choicesHrefForRecord, parseChoicesForm, readChoicesForm, writeChoicesForm } from "@/screens/portfolio-choices.form";
import { parseScenarioForm, scenarioFormFor } from "@/screens/portfolio-scenario.form";
import type { HoldingsScenarioRequest } from "@/types/holdings-scenario";

describe("choices form", () => {
  it("survives the address and keeps the rest of it", () => {
    const form = { ...EMPTY_CHOICES_FORM, choices: [{ name: "Hedge & sell", trades: "AAPL -50, SPY270618P00500000 2" }] };
    const written = writeChoicesForm(new URLSearchParams("fundAccountId=abc"), form);
    expect(readChoicesForm(new URLSearchParams(written.toString()))).toEqual(form);
    expect(written.get("fundAccountId")).toBe("abc");
    expect(readChoicesForm(new URLSearchParams())).toBeNull();
  });

  it("ignores an address it cannot read whole", () => {
    const read = (value: unknown) => readChoicesForm(new URLSearchParams({ [CHOICES_QUERY_KEYS[0]]: typeof value === "string" ? value : JSON.stringify(value) }));
    expect(read("{not json")).toBeNull();
    expect(read("null")).toBeNull();
    expect(read({ ...EMPTY_CHOICES_FORM, conditions: [] })).toBeNull();
    expect(read({ ...EMPTY_CHOICES_FORM, conditions: [{ ...EMPTY_CONDITION, price: -20 }] })).toBeNull();
    expect(read({ ...EMPTY_CHOICES_FORM, choices: Array(6).fill({ name: "x", trades: "" }) })).toBeNull();
  });

  it("leaves out choices without trades and names what cannot be read", () => {
    const parsed = parseChoicesForm({ ...EMPTY_CHOICES_FORM, choices: [{ name: "", trades: " " }, { name: "Sell", trades: "aapl -50" }] });
    expect(parsed).toMatchObject({ ok: true, request: { recordId: null, choices: [{ name: "Sell", trades: [{ symbol: "AAPL", quantity: -50 }] }] } });
    const wrong = parseChoicesForm({ ...EMPTY_CHOICES_FORM, conditions: [{ ...EMPTY_CONDITION, name: "Fall", price: "lots", days: "1.5", symbols: "AAPL" }, { ...EMPTY_CONDITION }], choices: [{ name: " ", trades: "AAPL 1" }] });
    expect(wrong.ok === false && wrong.problems).toEqual([
      "Enter a number for the price change in Fall.",
      "Enter whole days, zero or more, for the days that pass in Fall.",
      "\"AAPL\" in Fall is not a price change. Write a symbol and a percentage, such as AAPL -40.",
      "Give condition 2 a name.",
      "Give choice 1 a name."
    ]);
  });

  it("starts from a kept scenario with its own conditions first", () => {
    const url = new URL(choicesHrefForRecord({ recordId: "a".repeat(32), name: "Kept", assumptions: { priceChangePercent: -30, volatilityChangePoints: 12, rateChangeBasisPoints: 0, daysLater: 5, optionRatePercent: 3, optionDividendYieldPercent: 1, symbolMoves: [{ symbol: "AAPL", priceChangePercent: -40 }] } }, "abc"), "http://host");
    expect(url.hash).toBe("#portfolio-choices");
    expect(url.searchParams.get("fundAccountId")).toBe("abc");
    const form = readChoicesForm(url.searchParams)!;
    expect(form).toMatchObject({ recordId: "a".repeat(32), optionRate: "3", dividendYield: "1" });
    expect(form.conditions[0]).toEqual({ name: "As kept", price: "-30", volatility: "12", rate: "0", days: "5", symbols: "AAPL -40" });
  });

  it("asks a kept scenario again with the same assumptions", () => {
    const request: HoldingsScenarioRequest = { priceChangePercent: -12.5, symbolMoves: [{ symbol: "AAPL", priceChangePercent: -40 }, { symbol: "MSFT", priceChangePercent: 5 }], volatilityChangePoints: 15, rateChangeBasisPoints: -50, daysLater: 7,
      optionRatePercent: 4.25, optionDividendYieldPercent: 1.5, lossLimitPercent: 10, trades: [{ symbol: "AAPL", quantity: -50 }, { symbol: "BTC", quantity: 0.0000001 }] };
    expect(parseScenarioForm(scenarioFormFor(request))).toEqual({ ok: true, request });
    expect(parseScenarioForm(scenarioFormFor({ ...request, lossLimitPercent: null, trades: [], symbolMoves: [] }))).toMatchObject({ ok: true, request: { lossLimitPercent: null, trades: [], symbolMoves: [] } });
  });
});
