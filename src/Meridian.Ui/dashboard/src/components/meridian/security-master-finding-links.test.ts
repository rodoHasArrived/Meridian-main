import { describe, expect, it } from "vitest";
import { findingFieldPath, findingPassportHref } from "./security-master-finding-links";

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
});
