// @vitest-environment node
import { describe, expect, it } from "vitest";
import { retainedSharpe, strategyPerformance, runMoney, runReturn } from "./strategy-performance";
import type { WorkstationFinancialValueDto } from "@/types";

const evidence = (exactValue: string | null, basis: string, currency?: string): WorkstationFinancialValueDto =>
  ({ basis, exactValue, currency, availability: exactValue === null ? "Unavailable" : "Complete" });
const missing = "Not available";

describe("Retained strategy performance", () => {
  it.each([
    ["10000", "0.05", "1.20", "$10,000.00", "+5.00%", "1.20"],
    [null, "0.05", "Unavailable", missing, "+5.00%", missing],
    ["10000", null, "Unavailable", "$10,000.00", missing, missing],
    ["0", "0", "0", "$0.00", "0.00%", "0.00"],
    ["-500", "-0.02", "Unavailable", "-$500.00", "-2.00%", missing],
    ["-0.00", "-0.00", "-0.00", "$0.00", "0.00%", "0.00"]
  ] as const)("keeps P&L %s, return %s and Sharpe %s independent", (amount, ratio, sharpe, money, percent, score) => {
    expect(strategyPerformance({
      netPnlValue: evidence(amount, "NetPnl", "USD"), totalReturnValue: evidence(ratio, "TotalReturn"),
      totalReturn: 0.99, sharpe, sharpeMethodology: "Daily excess returns"
    })).toMatchObject({ pnl: money, totalReturn: percent, sharpe: score });
  });

  it("retains the original precision and makes unknown currency visible", () => {
    expect(runMoney(evidence("9007199254740993.125", "NetPnl", "EUR")).text).toBe("9,007,199,254,740,993.125 EUR");
    expect(runMoney(evidence("50", "NetPnl")).text).toBe("50 · Currency unavailable");
    expect(runReturn(evidence("0.050000000000000000000001", "TotalReturn")).text).toBe("+5.0000000000000000000001%");
  });

  it("keeps a small retained ratio in agreement across the run card and comparison response", () => {
    expect(retainedSharpe(1e-7, "Daily excess returns")).toEqual(retainedSharpe("0.0000001", "Daily excess returns"));
    expect(retainedSharpe(0, "Unavailable").sharpeExact).toBeNull();
    expect(retainedSharpe(Infinity, "Daily excess returns").sharpeExact).toBeNull();
  });

  it("rejects incompatible evidence and never promotes a proxy or formatted percentage", () => {
    const legacy = { pnl: "+90%", totalReturn: 0.05, sharpe: "4.5" };
    expect(strategyPerformance(legacy)).toMatchObject({ pnl: missing, totalReturn: "+5.00%", sharpe: missing });
    expect(strategyPerformance({ ...legacy, netPnlValue: evidence("0.05", "TotalReturn"), totalReturnValue: evidence("100", "NetPnl", "USD") }))
      .toMatchObject({ pnl: missing, totalReturn: missing, sharpeExact: null });
    expect(runMoney({ ...evidence("11", "NetPnl"), availability: "Partial", coveredCount: 1, totalCount: 2 }).exact).toBeNull();
    expect(strategyPerformance({ sharpe: "1.00%", sharpeMethodology: "Daily excess returns" }).sharpeExact).toBeNull();
  });
});
