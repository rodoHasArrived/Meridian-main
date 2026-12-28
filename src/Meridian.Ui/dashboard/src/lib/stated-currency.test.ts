import { describe, expect, it } from "vitest";
import { statedCurrencyCode } from "@/lib/stated-currency";
import { buildDailyBarDraft } from "@/screens/daily-bar-definition";
import { buildSourceResolutionQuery, DEFAULT_SOURCE_RESOLUTION_FORM } from "@/screens/data-screen.declarative-resolution.view-model";

describe("statedCurrencyCode", () => {
  it("folds case only when the case carries no meaning", () => {
    expect(["usd", " GBP ", "Gbp", "gbx"].map(statedCurrencyCode)).toEqual(["USD", "GBP", "GBP", "GBX"]);
    expect(["GBp", "ZAr"].map(statedCurrencyCode)).toEqual(["GBp", "ZAr"]);
  });

  it("sends a connector's declared pence to the server as pence", () => {
    const form = new FormData();
    for (const [name, value] of Object.entries({
      priceBasis: "raw", symbol: "VOD", from: "2026-01-05", to: "2026-01-06", page: "{}", path: "/v1/{{symbol}}", currency: "GBp"
    })) form.append(name, value);

    expect(JSON.parse(buildDailyBarDraft(form).request.definition).historicalBars.semantics.currency).toBe("GBp");
  });

  it("asks for pence when a source must price in pence", () => {
    const built = buildSourceResolutionQuery({ ...DEFAULT_SOURCE_RESOLUTION_FORM, symbol: "VOD", currency: "GBp" });

    expect(built.kind === "valid" && built.query.currency).toBe("GBp");
  });
});
