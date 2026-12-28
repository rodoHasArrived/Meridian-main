import { describe, expect, it } from "vitest";
import parityFixture from "@/test/fixtures/security-asset-term-form-parity.json";
import { findingFieldPath, findingPassportHref, passportFieldHref } from "./security-master-finding-links";

describe("security master finding links", () => {
  it("opens MA002 (missing coupon) on the coupon field and MA001 on maturity", () => {
    expect(findingFieldPath("MA002")).toBe("assetSpecificTerms.couponRate");
    expect(findingFieldPath(" ma001 ")).toBe("assetSpecificTerms.maturity");
    expect(findingPassportHref("sec-1", "MA002"))
      .toBe("/portfolio/asset-detail?securityId=sec-1&tab=passport&field=assetSpecificTerms.couponRate");
  });

  it("offers no field link for a finding that does not name one term", () => {
    expect(findingFieldPath("MA003")).toBeNull();
    expect(findingPassportHref("sec-1", "RC001")).toBeNull();
    expect(findingFieldPath(null)).toBeNull();
  });

  it("links every term the passport editor can select, and none it cannot", () => {
    const fields = parityFixture.assetClasses.flatMap((definition) => definition.fields);
    for (const field of fields) {
      for (const name of [field.key, ...field.aliases]) {
        const href = passportFieldHref("sec-1", `assetSpecificTerms.${name}`);
        if (field.scalarEditable) expect(href, name).toContain(`field=assetSpecificTerms.${name}`);
        else expect(href, name).toBeNull();
      }
    }
    expect(passportFieldHref("sec-1", "assetSpecificTerms.legs[0].notional")).toBeNull();
  });
});
