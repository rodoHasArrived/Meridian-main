import { describe, expect, it } from "vitest";
import type { SecurityAssetClassDefinition } from "@/lib/api/security-master-schema.api";
import {
  buildCreateDraftRequest,
  createDraftFormFromCoverageDraft,
  emptyCreateDraftForm,
  validateCreateDraftForm
} from "./security-create-draft.view-model";

const bondSchema: SecurityAssetClassDefinition = {
  assetClass: "Bond",
  termsVersion: 5,
  lotUnit: "FaceValue",
  cashFlowBehavior: "Scheduled",
  fields: [
    { key: "maturity", fieldPath: "assetSpecificTerms.maturity", label: "Maturity", type: "Date", editor: "Date", group: "Schedule", order: 1, required: true, scalarEditable: true, choices: [], aliases: [] },
    { key: "couponType", fieldPath: "assetSpecificTerms.couponType", label: "Coupon type", type: "String", editor: "Choice", group: "Coupon", order: 2, required: false, scalarEditable: true, choices: ["Fixed", "Floating"], aliases: [] },
    { key: "spreadBps", fieldPath: "assetSpecificTerms.spreadBps", label: "Spread (bps)", type: "Decimal", editor: "Decimal", group: "Coupon", order: 3, required: false, scalarEditable: true, choices: [], aliases: [] },
    { key: "isCallable", fieldPath: "assetSpecificTerms.isCallable", label: "Callable", type: "Boolean", editor: "Toggle", group: "Call", order: 4, required: false, scalarEditable: true, choices: [], aliases: [] }
  ]
};

describe("security create draft view-model", () => {
  it("refuses a form missing the required basics before review", () => {
    const problems = validateCreateDraftForm({ ...emptyCreateDraftForm("2026-11-30"), currency: "us" }, bondSchema);
    expect(Object.keys(problems).sort()).toEqual(["currency", "displayName", "identifiers", "justification", "term:maturity"]);
  });

  it.each([["GBp", "GBX"], ["GBx", "GBX"], ["usd", "USD"], ["GBP", "GBP"]])("sends a currency typed as %s as %s", (typed, sent) => {
    const form = { ...emptyCreateDraftForm("2026-11-30"), currency: typed };
    expect(validateCreateDraftForm(form, null).currency).toBeUndefined();
    expect(buildCreateDraftRequest(form, null).security.commonTerms).toMatchObject({ currency: sent });
  });

  it("types the term values and makes the first identifier primary", () => {
    const form = {
      ...emptyCreateDraftForm("2026-11-30"),
      assetClass: "Bond",
      displayName: "Acme 2031 FRN",
      identifiers: [{ kind: "Isin", value: "US0000000001" }, { kind: "Ticker", value: "ACME31" }],
      terms: { maturity: "2031-06-15", couponType: "Floating", spreadBps: "-10", isCallable: "false", unused: " " },
      justification: "New issue; offering memorandum attached."
    };

    expect(validateCreateDraftForm(form, bondSchema)).toEqual({});
    const request = buildCreateDraftRequest(form, bondSchema);
    expect(request.security.assetSpecificTerms).toEqual({ maturity: "2031-06-15", couponType: "Floating", spreadBps: -10, isCallable: false });
    expect(request.security.identifiers.map((identifier) => [identifier.kind, identifier.isPrimary]))
      .toEqual([["Isin", true], ["Ticker", false]]);
    expect(request.security.effectiveFrom).toBe("2026-11-30T00:00:00Z");
    expect(request.justification).toBe("New issue; offering memorandum attached.");
    expect(request.evidenceReference).toBeNull();
  });

  it("prefills from a Master-this coverage draft with its primary identifier first", () => {
    const form = createDraftFormFromCoverageDraft({
      symbol: "NEWCO", resolved: true, proposedSecurityId: "00000000-0000-0000-0000-000000000001", assetClass: "Equity",
      displayName: "NewCo Inc", exchange: "XNAS", currency: "USD", sourceSystem: "alpaca", provenance: "provider symbol search", notes: null,
      identifiers: [
        { kind: "Isin", value: "US0000000002", isPrimary: false, validFrom: "2026-01-01", validTo: null, provider: null },
        { kind: "Ticker", value: "NEWCO", isPrimary: true, validFrom: "2026-01-01", validTo: null, provider: null }
      ]
    }, "2026-11-30");

    expect(form.identifiers[0]).toEqual({ kind: "Ticker", value: "NEWCO" });
    expect(form.displayName).toBe("NewCo Inc");
    expect(form.justification).toContain("NEWCO");
  });
});
