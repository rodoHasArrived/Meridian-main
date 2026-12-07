import { describe, expect, it } from "vitest";
import {
  EMPTY_WATCH_CONDITION_FORM,
  formFromRevision,
  parseWatchConditionForm
} from "@/screens/portfolio-watch-conditions.form";
import type { PortfolioWatchMetricDescriptor } from "@/types/portfolio-watch-conditions";

const metrics: PortfolioWatchMetricDescriptor[] = [
  { metric: "gross-exposure", label: "Gross exposure", unit: "money", description: "", minimumThreshold: 0, maximumThreshold: null, allowsSymbol: false },
  { metric: "symbol-share-of-gross", label: "Share of gross exposure", unit: "percent", description: "", minimumThreshold: 0, maximumThreshold: 100, allowsSymbol: true },
  { metric: "position-count", label: "Open positions", unit: "count", description: "", minimumThreshold: 0, maximumThreshold: null, allowsSymbol: false }
];

describe("parseWatchConditionForm", () => {
  it("builds a flag-only definition, accepting separators and a trailing percent sign", () => {
    const result = parseWatchConditionForm({
      ...EMPTY_WATCH_CONDITION_FORM,
      name: "  Apple concentration ", metric: "symbol-share-of-gross", threshold: "25 %", symbol: " aapl ", reason: "IC review"
    }, metrics, { requireReason: true });

    expect(result).toEqual({
      ok: true,
      reason: "IC review",
      definition: {
        name: "Apple concentration", metric: "symbol-share-of-gross", comparator: "above", threshold: 25,
        symbol: "AAPL", action: "flag-for-investigation", note: null
      }
    });
    expect(parseWatchConditionForm({ ...EMPTY_WATCH_CONDITION_FORM, name: "Gross", metric: "gross-exposure", threshold: "1,250,000" },
      metrics, { requireReason: false })).toMatchObject({ ok: true, definition: { threshold: 1_250_000 } });
  });

  it("uses the host's ranges and units instead of guessing", () => {
    const outOfRange = parseWatchConditionForm({ ...EMPTY_WATCH_CONDITION_FORM, name: "Share", metric: "symbol-share-of-gross", threshold: "150" },
      metrics, { requireReason: false });
    const fractionalCount = parseWatchConditionForm({ ...EMPTY_WATCH_CONDITION_FORM, name: "Count", metric: "position-count", threshold: "2.5" },
      metrics, { requireReason: false });
    const symbolOnWholeBook = parseWatchConditionForm({ ...EMPTY_WATCH_CONDITION_FORM, name: "Gross", metric: "gross-exposure", threshold: "10", symbol: "AAPL" },
      metrics, { requireReason: false });
    const notANumber = parseWatchConditionForm({ ...EMPTY_WATCH_CONDITION_FORM, name: "Gross", metric: "gross-exposure", threshold: "1e6" },
      metrics, { requireReason: true });

    expect(outOfRange).toEqual({ ok: false, problems: ["Share of gross exposure thresholds go up to 100."] });
    expect(fractionalCount).toEqual({ ok: false, problems: ["A position count threshold must be a whole number."] });
    expect(symbolOnWholeBook).toEqual({ ok: false, problems: ["Gross exposure covers the whole portfolio; remove the symbol."] });
    expect(notANumber).toEqual({ ok: false, problems: ["Enter the threshold as a number.", "Say why you are saving this change."] });
  });

  it("round-trips a saved revision into the editor with an empty reason", () => {
    const form = formFromRevision({
      revision: 3, changedBy: "pm", changedAtUtc: "2026-12-07T09:00:00Z", reason: "Earlier", restoredFromRevision: null,
      definition: { name: "Fewer than 3", metric: "position-count", comparator: "below", threshold: 3, symbol: null, action: "flag-for-investigation", note: "Rebuild" }
    }, "shared");

    expect(form).toEqual({
      visibility: "shared", name: "Fewer than 3", metric: "position-count", comparator: "below", threshold: "3", symbol: "", note: "Rebuild", reason: ""
    });
  });
});
