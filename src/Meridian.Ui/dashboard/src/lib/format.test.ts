// @vitest-environment node
import { describe, expect, it, vi } from "vitest";
import {
  currencyMinorUnitPrecision,
  formatCount,
  formatMoney,
  formatQuantity,
  formatUtcDate,
  formatUtcTimestamp,
  formatAmountWithCode,
  formatCompactCurrency,
  formatCurrency,
  formatCurrencyWithCode,
  formatDecimal,
  formatFixed,
  formatNumber,
  formatPercent,
  formatPrefixedCurrency,
  formatRatioAsPercent,
  formatSignedCurrency,
  formatPnl,
  normalizeFinancialLabel,
  pnlToneForValue,
  pluralizeCount,
  withIndefiniteArticle
} from "@/lib/format";
import { currencyMinorUnits } from "@/lib/exact-decimal";

describe("formatNumber", () => {
  it("groups thousands and caps fraction digits at two by default", () => {
    expect(formatNumber(1234567.891)).toBe("1,234,567.89");
    expect(formatNumber(1234.5)).toBe("1,234.5");
  });

  it("honours explicit fraction digit bounds", () => {
    expect(formatNumber(12, { minimumFractionDigits: 2 })).toBe("12.00");
    expect(formatNumber(0.123456, { maximumFractionDigits: 4 })).toBe("0.1235");
  });

  it("preserves tiny nonzero observations with explicitly requested scientific notation", () => {
    expect(formatNumber(1e-9, { notation: "scientific", maximumFractionDigits: 11 })).toBe("1E-9");
    expect(formatNumber(1e-100, { notation: "scientific", maximumFractionDigits: 11 })).toBe("1E-100");
    expect(formatNumber(0, { notation: "scientific" })).toBe("0E0");
  });

  it("renders the fallback for null, undefined, and non-finite values", () => {
    expect(formatNumber(null)).toBe("Not available");
    expect(formatNumber(undefined)).toBe("Not available");
    expect(formatNumber(Number.NaN, { fallback: "0" })).toBe("0");
  });

  it("signs positives and negatives explicitly when signed, leaving zero unsigned", () => {
    expect(formatNumber(1234.5, { signed: true })).toBe("+1,234.5");
    expect(formatNumber(-1234.5, { signed: true })).toBe("-1,234.5");
    expect(formatNumber(0, { signed: true })).toBe("0");
    expect(formatNumber(-0, { signed: true })).toBe("0");
    expect(formatNumber(0.001, { signed: true, minimumFractionDigits: 2 })).toBe("+0.00");
    expect(formatNumber(Number.NaN, { signed: true, fallback: "Unavailable" })).toBe("Unavailable");
  });
});

describe("formatDecimal", () => {
  it("pins exactly the requested fraction digits and groups thousands", () => {
    expect(formatDecimal(0.84, 2)).toBe("0.84");
    expect(formatDecimal(1.5, 3)).toBe("1.500");
    expect(formatDecimal(1234.5, 2)).toBe("1,234.50");
    expect(formatDecimal(-12.345678, 6)).toBe("-12.345678");
    expect(formatDecimal(42.4, 0)).toBe("42");
    expect(formatDecimal(-0, 2)).toBe("0.00");
  });

  it("signs explicitly when asked and renders the fallback for missing values", () => {
    expect(formatDecimal(1.234, 2, { signed: true })).toBe("+1.23");
    expect(formatDecimal(-1.234, 2, { signed: true })).toBe("-1.23");
    expect(formatDecimal(null, 2)).toBe("Not available");
    expect(formatDecimal(Number.NaN, 2, { fallback: "Unavailable" })).toBe("Unavailable");
  });
});

describe("formatFixed", () => {
  it("renders ungrouped machine-readable fixed-point strings for geometry", () => {
    expect(formatFixed(12.5, 2)).toBe("12.50");
    expect(formatFixed(1234.567, 1)).toBe("1234.6");
    expect(formatFixed(-0, 1)).toBe("0.0");
    expect(formatFixed(100 / 3, 2)).toBe("33.33");
  });
});

describe("formatPercent", () => {
  it("appends a percent sign to values already in percent units", () => {
    expect(formatPercent(42.5)).toBe("42.5%");
    expect(formatPercent(0)).toBe("0%");
  });

  it("renders the fallback for non-finite values", () => {
    expect(formatPercent(null, { fallback: "Not measured" })).toBe("Not measured");
  });

  it("signs the value when signed", () => {
    expect(formatPercent(12.34, { signed: true, minimumFractionDigits: 1, maximumFractionDigits: 1 })).toBe("+12.3%");
    expect(formatPercent(-5, { signed: true, minimumFractionDigits: 1, maximumFractionDigits: 1 })).toBe("-5.0%");
    expect(formatPercent(0, { signed: true })).toBe("0%");
  });
});

describe("formatRatioAsPercent", () => {
  it("scales fraction-unit values into percent display", () => {
    expect(formatRatioAsPercent(0.425)).toBe("42.5%");
    expect(formatRatioAsPercent(1)).toBe("100%");
    expect(formatRatioAsPercent(0)).toBe("0%");
  });

  it("differs from formatPercent by exactly 100x for the same input", () => {
    expect(formatPercent(0.425)).toBe("0.43%");
    expect(formatRatioAsPercent(0.425)).toBe("42.5%");
  });

  it("honours fraction digit bounds and the fallback", () => {
    expect(formatRatioAsPercent(0.12345, { maximumFractionDigits: 1 })).toBe("12.3%");
    expect(formatRatioAsPercent(null, { fallback: "Unavailable" })).toBe("Unavailable");
    expect(formatRatioAsPercent(Number.NaN, { fallback: "Unavailable" })).toBe("Unavailable");
  });

  it("signs the scaled value when signed", () => {
    expect(formatRatioAsPercent(0.1234, { signed: true, minimumFractionDigits: 2 })).toBe("+12.34%");
    expect(formatRatioAsPercent(-0.05, { signed: true, minimumFractionDigits: 2 })).toBe("-5.00%");
    expect(formatRatioAsPercent(0, { signed: true, minimumFractionDigits: 2 })).toBe("0.00%");
  });
});

describe("formatCurrency", () => {
  it("reuses formatting rules across amounts and evicts old rules across books", () => {
    const constructors = vi.spyOn(Intl, "NumberFormat");
    try {
      expect(formatCurrency(1, { currency: " NZD " })).toBe("NZ$1.00");
      constructors.mockClear();
      expect(formatCurrency(-2, { currency: "NZD" })).toBe("-NZ$2.00");
      expect(constructors).not.toHaveBeenCalled();
      for (let digits = 0; digits < 17; digits++) {
        for (const currency of ["USD", "EUR"]) {
          formatCurrency(1, { currency, minimumFractionDigits: digits, maximumFractionDigits: digits });
        }
      }
      constructors.mockClear();
      expect(formatCurrency(0, { currency: "NZD" })).toBe("NZ$0.00");
      expect(constructors).toHaveBeenCalledTimes(1);
    } finally {
      constructors.mockRestore();
    }
  });

  it("separates notation, precision and invalid requests when interleaved", () => {
    expect(formatCurrency(1200)).toBe("$1,200.00");
    expect(formatCurrency(1200, { notation: "compact", minimumFractionDigits: 2 })).toBe("$1.20K");
    expect(formatCurrency(1200, { minimumFractionDigits: 0 })).toBe("$1,200");
    expect(formatCurrency(1.235, { maximumFractionDigits: 3 })).toBe("$1.235");
    expect(formatCurrency(1200, { minimumFractionDigits: 4 })).toBe("USD 1,200");
    expect(formatCurrency(null, { fallback: "Pending" })).toBe("Pending");
    expect(formatCurrency(1200)).toBe("$1,200.00");
  });

  it("formats USD with symbol and cents by default", () => {
    expect(formatCurrency(1234.5)).toBe("$1,234.50");
    expect(formatCurrency(-1234.5)).toBe("-$1,234.50");
  });

  it("formats other ISO codes", () => {
    expect(formatCurrency(1234.5, { currency: "EUR" })).toBe("€1,234.50");
  });

  it("supports whole-dollar rendering", () => {
    expect(formatCurrency(1234.56, { maximumFractionDigits: 0 })).toBe("$1,235");
  });

  it("supports optional cents", () => {
    expect(formatCurrency(1200, { minimumFractionDigits: 0 })).toBe("$1,200");
    expect(formatCurrency(1200.5, { minimumFractionDigits: 0 })).toBe("$1,200.5");
  });

  it("falls back to a code-prefixed rendering for unknown codes", () => {
    expect(formatCurrency(1234.56, { currency: "??" })).toBe("?? 1,234.56");
  });

  it("treats blank codes as USD", () => {
    expect(formatCurrency(5, { currency: "" })).toBe("$5.00");
  });

  it("renders the fallback for non-finite values", () => {
    expect(formatCurrency(null)).toBe("Not available");
    expect(formatCurrency(Number.NaN, { fallback: "$0.00" })).toBe("$0.00");
  });
});

describe("formatPrefixedCurrency", () => {
  it("prefixes the sign ahead of the dollar symbol", () => {
    expect(formatPrefixedCurrency(1234.567)).toBe("$1,234.57");
    expect(formatPrefixedCurrency(-1234.567)).toBe("-$1,234.57");
  });

  it("supports whole-dollar and fixed-cent renderings", () => {
    expect(formatPrefixedCurrency(1234.56, { maximumFractionDigits: 0 })).toBe("$1,235");
    expect(formatPrefixedCurrency(5, { minimumFractionDigits: 2 })).toBe("$5.00");
  });

  it("renders the fallback for non-finite values", () => {
    expect(formatPrefixedCurrency(Number.POSITIVE_INFINITY)).toBe("Not available");
  });
});

describe("formatSignedCurrency", () => {
  it("always renders an explicit sign", () => {
    expect(formatSignedCurrency(1234.5, { minimumFractionDigits: 2 })).toBe("+$1,234.50");
    expect(formatSignedCurrency(-1234.5, { minimumFractionDigits: 2 })).toBe("-$1,234.50");
  });

  it("treats zero as positive unless a zero label is provided", () => {
    expect(formatSignedCurrency(0, { maximumFractionDigits: 0 })).toBe("+$0");
    expect(formatSignedCurrency(0, { zeroLabel: "$0" })).toBe("$0");
  });

  it("renders the fallback for non-finite values", () => {
    expect(formatSignedCurrency(null)).toBe("Not available");
  });
});

describe("formatCompactCurrency", () => {
  it("abbreviates thousands and millions", () => {
    expect(formatCompactCurrency(1_234_567)).toBe("$1.2M");
    expect(formatCompactCurrency(3_450)).toBe("$3.5K");
    expect(formatCompactCurrency(512.4)).toBe("$512");
    expect(formatCompactCurrency(-2_500_000)).toBe("-$2.5M");
  });

  it("renders the fallback for non-finite values", () => {
    expect(formatCompactCurrency(undefined)).toBe("Not available");
  });
});

describe("formatAmountWithCode", () => {
  it("suffixes the currency code when present", () => {
    expect(formatAmountWithCode(1234.5, "USD")).toBe("1,234.50 USD");
    expect(formatAmountWithCode(1234.5, null)).toBe("1,234.50");
    expect(formatAmountWithCode(1234.5, "  ")).toBe("1,234.50");
  });

  it("renders the fallback for non-finite values", () => {
    expect(formatAmountWithCode(Number.NaN, "USD", { fallback: "-" })).toBe("-");
  });

  it("signs the amount when signed, leaving zero unsigned", () => {
    expect(formatAmountWithCode(1234.5, "EUR", { signed: true, minimumFractionDigits: 0 })).toBe("+1,234.5 EUR");
    expect(formatAmountWithCode(-12, "EUR", { signed: true, minimumFractionDigits: 0 })).toBe("-12 EUR");
    expect(formatAmountWithCode(0, "EUR", { signed: true, minimumFractionDigits: 0 })).toBe("0 EUR");
  });
});

describe("formatCurrencyWithCode", () => {
  it.each([
    [100, "EUR", false, "€100 EUR"],
    [-100, "GBP", false, "-£100 GBP"],
    [100, " eur ", true, "+€100.00 EUR"],
    [-100, "EUR", true, "-€100.00 EUR"],
    [0, "EUR", true, "€0 EUR"],
    [100, "USD", false, "$100 USD"],
    [100, "AED", false, "AED\u00a0100"],
    [-100, "AED", true, "-AED\u00a0100.00"],
    [100, "??", false, "?? 100"],
    [-0, "USD", true, "$0 USD"],
    [-0, "EUR", false, "€0 EUR"],
    // No currency is known, so none is assumed: a bare amount, never "$".
    [100, "", false, "100"],
    [Number.NaN, "EUR", true, "Not available"]
  ])("formats %s in %s (signed: %s)", (value, currency, signed, expected) => {
    expect(formatCurrencyWithCode(value, currency, { signed })).toBe(expected);
  });
});

describe("withIndefiniteArticle", () => {
  it("picks the article by the sound of the first word", () => {
    expect(withIndefiniteArticle("Operator")).toBe("an Operator");
    expect(withIndefiniteArticle("Admin")).toBe("an Admin");
    expect(withIndefiniteArticle("Viewer")).toBe("a Viewer");
    expect(withIndefiniteArticle("user")).toBe("a user");
    expect(withIndefiniteArticle("one-time code")).toBe("a one-time code");
    expect(withIndefiniteArticle("hour")).toBe("an hour");
  });
});

describe("pluralizeCount", () => {
  it("uses the singular noun for exactly one and appends 's' otherwise", () => {
    expect(pluralizeCount(1, "item")).toBe("1 item");
    expect(pluralizeCount(0, "item")).toBe("0 items");
    expect(pluralizeCount(3, "item")).toBe("3 items");
  });

  it("honours an explicit plural for irregular nouns", () => {
    expect(pluralizeCount(1, "entry", { plural: "entries" })).toBe("1 entry");
    expect(pluralizeCount(2, "entry", { plural: "entries" })).toBe("2 entries");
    expect(pluralizeCount(2, "anomaly", { plural: "anomalies" })).toBe("2 anomalies");
  });

  it("localizes the count when requested", () => {
    expect(pluralizeCount(1234, "row", { localizeCount: true })).toBe("1,234 rows");
    expect(pluralizeCount(1234, "row")).toBe("1234 rows");
  });
});

describe("formatCount", () => {
  it("groups with the en-US locale whatever the host locale, and falls back for non-finite input", () => {
    expect(formatCount(1234567)).toBe("1,234,567");
    expect(formatCount(0)).toBe("0");
    expect(formatCount(Number.NaN)).toBe("Not available");
    expect(formatCount(null, { fallback: "Unavailable" })).toBe("Unavailable");
  });

  it("signs the count when signed", () => {
    expect(formatCount(1234, { signed: true })).toBe("+1,234");
    expect(formatCount(-3, { signed: true })).toBe("-3");
    expect(formatCount(0, { signed: true })).toBe("0");
  });
});

describe("formatMoney", () => {
  it("uses the currency's minor units and parentheses for negatives in the accounting context", () => {
    expect(formatMoney(1234.5, { context: "accounting" })).toBe("$1,234.50");
    expect(formatMoney(-1234.5, { context: "accounting" })).toBe("($1,234.50)");
    expect(formatMoney(-500, { context: "accounting", currency: "EUR" })).toBe("(€500.00)");
    expect(formatMoney(1500, { context: "accounting", currency: "JPY" })).toBe("¥1,500");
    expect(formatMoney(-12.5, { context: "accounting", currency: null })).toBe("(12.50)");
  });

  it("uses instrument precision and a minus sign for trading, and whole units for summaries", () => {
    expect(formatMoney(-0.0125, { context: "trading", decimals: 4 })).toBe("-$0.0125");
    expect(formatMoney(3100, { context: "trading", signed: true })).toBe("+$3,100.00");
    expect(formatMoney(3100.4, { context: "summary", signed: true })).toBe("+$3,100");
    expect(formatMoney(undefined)).toBe("Not available");
  });

  it("formats decimal strings exactly from their digits, never through a float", () => {
    // 12345678901234.565 has no exact binary float; parseFloat would round it to ...234.56.
    expect(formatMoney("12345678901234.565")).toBe("$12,345,678,901,234.57");
    expect(formatMoney("1.005")).toBe("$1.01");
    expect(formatMoney("-1234.5", { context: "accounting" })).toBe("($1,234.50)");
    expect(formatMoney("-0.0125", { decimals: 4 })).toBe("-$0.0125");
    expect(formatMoney("3100.40", { context: "summary", signed: true })).toBe("+$3,100");
    expect(formatMoney("1500", { currency: "JPY" })).toBe("¥1,500");
    expect(formatMoney("99999999999999999999.995", { currency: null })).toBe("100,000,000,000,000,000,000.00");
  });

  it("uses the shared ISO 4217 minor units where the browser's own data differs", () => {
    // Intl gives 0 decimals for all of these.
    expect(formatMoney("1234.567", { currency: "IQD" })).toBe("IQD\u00a01,234.567");
    expect(formatMoney("-1234.5", { currency: "IQD", context: "accounting" })).toBe("(IQD\u00a01,234.500)");
    expect(formatMoney("1234.5", { currency: "HUF" })).toBe("HUF\u00a01,234.50");
    expect(formatMoney("1234.5", { currency: "IQD", context: "summary" })).toBe("IQD\u00a01,235");
  });

  it("keeps every minor unit in Intl-formatted currency, and leaves 2-decimal and yen output alone", () => {
    expect(formatCurrency(1234.567, { currency: "IQD" })).toBe("IQD\u00a01,234.567");
    expect(formatCurrency(1234.5, { currency: "KWD" })).toBe("KWD\u00a01,234.500");
    expect(formatCurrency(1.2345, { currency: "CLF" })).toBe("CLF\u00a01.2345");
    expect(formatCurrency(1234.5, { currency: "HUF" })).toBe("HUF\u00a01,234.50");
    expect(formatCurrency(1234.567)).toBe("$1,234.57");
    expect(formatCurrency(1234, { currency: "JPY" })).toBe("¥1,234");
    expect(formatCurrency(1234.5, { currency: "JPY" })).toBe("¥1,234.5");
    expect(formatCurrency(1234.567, { currency: "IQD", maximumFractionDigits: 0 })).toBe("IQD\u00a01,235");
    expect(formatCurrency(1_250_000, { currency: "KWD", notation: "compact" })).toBe("KWD\u00a01.25M");
    expect(formatCurrency(1_250_000, { notation: "compact" })).toBe("$1.25M");
  });

  it("suggests the policy precision the server requires for every currency code", () => {
    const letters = [..."ABCDEFGHIJKLMNOPQRSTUVWXYZ"];
    const codes = letters.flatMap((a) => letters.flatMap((b) => letters.map((c) => a + b + c)));
    expect(codes.filter((code) => currencyMinorUnitPrecision(code) !== currencyMinorUnits(code))).toEqual([]);
    expect([" iqd ", "", "US-D"].map(currencyMinorUnitPrecision)).toEqual([3, 2, 2]);
  });

  it("reads money-ish strings and falls back for text that is not a number", () => {
    expect(formatMoney("(1,234.00)")).toBe("-$1,234.00");
    expect(formatMoney("1,234.00-", { context: "accounting", currency: "EUR" })).toBe("(€1,234.00)");
    expect(formatMoney("not a number")).toBe("Not available");
    expect(formatMoney("", { fallback: "Not recorded" })).toBe("Not recorded");
    expect(formatMoney(Number.NaN)).toBe("Not available");
  });

  it("matches Intl for numbers, including ties and currencies Intl spells with a code", () => {
    expect(formatMoney(1.005)).toBe("$1.01");
    expect(formatMoney(2.675)).toBe("$2.68");
    expect(formatMoney(1234.5, { currency: "CAD" })).toBe("CA$1,234.50");
    expect(formatMoney(1234.5, { currency: "CHF" })).toBe("CHF 1,234.50");
    expect(formatMoney(5, { currency: "US-D" })).toBe("US-D 5.00");
  });

  it("covers the statement options: parentheses, zero dash, explicit sign and U+2212 minus", () => {
    expect(formatMoney("-42.5", { convention: "statement", currency: null })).toBe("−42.50");
    expect(formatMoney("-1234", { convention: "statement", currency: "USD", parens: true })).toBe("($1,234.00)");
    expect(formatMoney("5", { convention: "statement", currency: "ZZZ" })).toBe("ZZZ 5.00");
    expect(formatMoney("0.00", { zeroDash: true })).toBe("—");
    expect(formatMoney("18.4", { convention: "statement", currency: null, signed: true })).toBe("+18.40");
    expect(formatMoney(-12.5, { context: "accounting", currency: null, parens: false })).toBe("-12.50");
  });

  it("shows a value that rounds to zero unsigned", () => {
    expect(formatMoney("-0.001")).toBe("$0.00");
    expect(formatMoney(0.001, { signed: true })).toBe("$0.00");
    expect(formatMoney("-0.004", { context: "accounting" })).toBe("$0.00");
  });
});

describe("formatQuantity", () => {
  it("formats at instrument precision with an optional sign", () => {
    expect(formatQuantity(1250)).toBe("1,250");
    expect(formatQuantity(0.012345)).toBe("0.0123");
    expect(formatQuantity(12.5, { signed: true })).toBe("+12.5");
    expect(formatQuantity(414.2, { minDecimals: 2, maxDecimals: 2 })).toBe("414.20");
  });
});

describe("UTC date labels", () => {
  it("always carries the year so a ledger or evidence timestamp is unambiguous", () => {
    expect(formatUtcTimestamp(new Date("2026-06-30T18:05:00Z"))).toBe("Jun 30, 2026, 18:05 UTC");
    expect(formatUtcTimestamp(new Date("2025-01-01T00:00:00Z"))).toBe("Jan 1, 2025, 00:00 UTC");
    expect(formatUtcTimestamp(new Date("not a time"))).toBe("Invalid Date");
    expect(formatUtcDate(new Date("2026-05-03T23:59:00Z"))).toBe("May 3, 2026");
  });
});


describe("formatPnl", () => {
  it("signs every non-zero amount, groups thousands and fixes decimals", () => {
    expect(formatPnl(1234.5)).toBe("+$1,234.50");
    expect(formatPnl(-1234.5)).toBe("-$1,234.50");
    expect(formatPnl(0)).toBe("$0.00");
    expect(formatPnl(90, { decimals: 0 })).toBe("+$90");
    expect(formatPnl(-4, { currency: "EUR" })).toBe("-€4.00");
  });

  it("renders the fallback for a missing value", () => {
    expect(formatPnl(null)).toBe("Not available");
    expect(formatPnl(Number.NaN, { fallback: "Not recorded" })).toBe("Not recorded");
  });
});

describe("pnlToneForValue", () => {
  it("is green for a gain, red for a loss and neutral otherwise", () => {
    expect(pnlToneForValue(0.01)).toBe("success");
    expect(pnlToneForValue(-0.01)).toBe("danger");
    expect(pnlToneForValue(0)).toBe("default");
    expect(pnlToneForValue(null)).toBe("default");
  });
});

describe("normalizeFinancialLabel", () => {
  it.each([
    ["Unrealized PnL", "Unrealized P&L"],
    ["Net P/L", "Net P&L"],
    ["P & L impact", "P&L impact"],
    ["Total P and L", "Total P&L"],
    ["Realized P&L", "Realized P&L"]
  ])("spells %s as %s", (label, expected) => {
    expect(normalizeFinancialLabel(label)).toBe(expected);
  });

  it("leaves identifiers and unrelated words alone", () => {
    expect(normalizeFinancialLabel("unrealizedPnl")).toBe("unrealizedPnl");
    expect(normalizeFinancialLabel("Open positions")).toBe("Open positions");
  });
});
