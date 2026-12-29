// @vitest-environment node
import { readFileSync } from "node:fs";
import { resolve } from "node:path";
import { currencyMinorUnits, equalExactDecimals, formatExactDecimal, parseExactDecimal, readLegacyFinancialText, subtractExactDecimals, sumExactDecimals } from "./exact-financial-value";

describe("exact financial values", () => {
  it("retains decimal digits beyond binary-number precision", () => {
    expect(formatExactDecimal("9007199254740993.125", { currency: "KWD" })).toBe("9,007,199,254,740,993.125");
    expect(sumExactDecimals(["9007199254740993.01", "0.02"])).toBe("9007199254740993.03");
    expect(sumExactDecimals(["0.1", "0.2", "-0.3"])).toBe("0.0");
  });

  it("retains source scale and sign across plain decimal forms", () => {
    expect(parseExactDecimal("  −00012.3400 ")).toEqual({ coefficient: -123400n, scale: 4 });
    expect(parseExactDecimal("+001.")).toEqual({ coefficient: 1n, scale: 0 });
    expect(parseExactDecimal("-0.00")).toEqual({ coefficient: 0n, scale: 2 });
    expect(parseExactDecimal("0." + "0".repeat(27) + "1")).toEqual({ coefficient: 1n, scale: 28 });
    expect(parseExactDecimal("9".repeat(512))?.coefficient).toBe(10n ** 512n - 1n);
    expect(parseExactDecimal("9".repeat(513))).toBeNull();
  });

  it("keeps display tokens out of strict values and bounds shared exponents", () => {
    for (const value of [".5", "1,000", "(1)", "1 USD", "1 2", "1e401", "1e-401"]) {
      expect(parseExactDecimal(value)).toBeNull();
    }
    expect(parseExactDecimal("-1.20e-2")).toEqual({ coefficient: -120n, scale: 4 });
    expect(parseExactDecimal("1e-400")).toEqual({ coefficient: 1n, scale: 400 });
  });

  it("subtracts exact operands and preserves missing inputs", () => {
    expect(subtractExactDecimals("9007199254740993.00000001", "9007199254740993.00000000")).toBe("0.00000001");
    expect(subtractExactDecimals("0.3", "0.2")).toBe("0.1");
    expect(subtractExactDecimals("0.00", "0.00")).toBe("0.00");
    expect(subtractExactDecimals(null, "0")).toBeNull();
    expect(subtractExactDecimals("0", "Not recorded")).toBeNull();
  });

  it.each([["JPY", 0], ["KWD", 3], ["CLF", 4], ["UYW", 4], ["BYR", 0], ["BYN", 2], ["USD", 2], ["jpy", 0]])("uses shared minor units for %s", (currency, digits) => {
    expect(currencyMinorUnits(currency)).toBe(digits);
  });

  it("gives every currency code the precision in the shared C# table", () => {
    const source = readFileSync(resolve(process.cwd(), "../../Meridian.Contracts/Ledger/CurrencyMinorUnits.cs"), "utf8");
    const arms = [...source.matchAll(/((?:"[A-Z]{3}"(?:\s+or\s+)?)+)\s*=>\s*(\d)/g)];
    const shared = new Map(arms.flatMap(([, codes, digits]) => [...codes.matchAll(/[A-Z]{3}/g)].map(([code]) => [code, Number(digits)] as const)));
    expect(new Set(shared.values())).toEqual(new Set([0, 3, 4]));

    // Try all 17,576 codes, so a currency listed on only one side fails too.
    const letters = [..."ABCDEFGHIJKLMNOPQRSTUVWXYZ"];
    const codes = letters.flatMap((a) => letters.flatMap((b) => letters.map((c) => a + b + c)));
    expect(codes.filter((code) => currencyMinorUnits(code) !== (shared.get(code) ?? 2))).toEqual([]);
  });

  it("rounds display half away from zero, with carries and explicit signs", () => {
    expect(formatExactDecimal("999.995", { currency: "USD" })).toBe("1,000.00");
    expect(formatExactDecimal("-1.005", { currency: "USD" })).toBe("−1.01");
    expect(formatExactDecimal("-0.001", { currency: "USD" })).toBe("0.00");
    expect(formatExactDecimal("1.5", { currency: "JPY", signed: true })).toBe("+2");
    expect(formatExactDecimal("10000", { currency: "BYR" })).toBe("10,000");
    expect(formatExactDecimal("-100.5", { currency: "BYR" })).toBe("−101");
    expect(formatExactDecimal("-5", { parens: true })).toBe("(5.00)");
  });

  it.each([null, undefined, "", "—", "1a2", "12,34", "NaN", Infinity, "1e9999"])("keeps missing/malformed input %s out of financial arithmetic", (value) => {
    expect(parseExactDecimal(value)).toBeNull();
    expect(formatExactDecimal(value)).toBeNull();
  });

  it("handles legacy finite numbers and exponent notation without floating arithmetic", () => {
    expect(formatExactDecimal("1e-7", { decimals: 8 })).toBe("0.00000010");
    expect(formatExactDecimal(1e21)).toBe("1,000,000,000,000,000,000,000.00");
    expect(equalExactDecimals("25.000", 25)).toBe(true);
    expect(equalExactDecimals("9007199254740993", 9007199254740992)).toBe(false);
  });

  it("reads only deliberate legacy display syntax without assigning a currency code", () => {
    expect(readLegacyFinancialText("($1,000.25)")).toEqual({ value: "-1000.25", unit: "$" });
    expect(readLegacyFinancialText("-12.34")).toEqual({ value: "-12.34", unit: undefined });
    expect(readLegacyFinancialText("USD 123")).toEqual({ value: null });
  });
});
