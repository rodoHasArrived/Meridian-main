import type { SecurityIdentityDrillIn, SecurityMasterEntry } from "@/types";
import type { SourceAgreementDisagreement } from "@/types/source-agreement.types";
import { marketDataTickers, readSourceAgreementDate, readSourceAgreementEventType, toleranceMultiple } from "./instrument-dossier.source-agreement.view-model";

const entry = (kind: string | null, value: string | null) => ({ securityId: "s", displayName: "X", status: "Active", classification: { assetClass: "Equity", subType: null, primaryIdentifierKind: kind, primaryIdentifierValue: value }, economicDefinition: { currency: "USD" } }) as SecurityMasterEntry;
const identifier = (kind: string, value: string, validFrom: string, validTo: string | null, isPrimary = false) => ({ kind, value, isPrimary, validFrom, validTo, provider: null });
const identity = (identifiers: SecurityIdentityDrillIn["identifiers"]) => ({ identifiers }) as SecurityIdentityDrillIn;
const asOf = new Date("2026-12-07T05:00:00Z");

describe("source agreement view model", () => {
  it("offers only tickers in force on the date, normalized and de-duplicated", () => {
    const tickers = marketDataTickers(identity([
      identifier("Ticker", "fb", "2004-01-01", "2022-06-08"),
      identifier("Ticker", "meta", "2022-06-09", null, true),
      identifier("Ticker", "META", "2022-06-09", null),
      identifier("Ticker", "FUTR", "2027-01-01", null),
      identifier("Isin", "US30303M1027", "2004-01-01", null)
    ]), entry("Isin", "US30303M1027"), asOf);
    expect(tickers.map(t => t.value)).toEqual(["META"]);
    expect(tickers[0].provenance).toBe("Security Master ticker (primary)");
  });

  it("never substitutes an undated primary for missing or expired history", () => {
    const primary = entry("Ticker", "MSFT");
    expect(marketDataTickers(null, primary, asOf)).toEqual([]);
    const expired = identity([identifier("Ticker", "MSFT", "2020-01-01", "2026-12-07")]);
    expect(marketDataTickers(expired, primary, asOf)).toEqual([]);
    expect(marketDataTickers(identity([]), primary, new Date("2000-01-01"))).toEqual([]);
    expect(marketDataTickers(identity([]), primary)[0].provenance).toContain("validity window unavailable");
  });

  it("requires coverage of the UTC day with an exclusive end, including offset boundaries", () => {
    const ids = identity([
      identifier("Ticker", "END", "2026-12-06T19:00:00-05:00", "2026-12-07T19:00:00-05:00"),
      identifier("Ticker", "PART", "2026-12-07T01:00:00Z", null),
      identifier("Ticker", "OLD", "2020-01-01", "2026-12-07T23:59:59Z")
    ]);
    expect(marketDataTickers(ids, entry("Ticker", "OLD"), asOf).map(t => t.value)).toEqual(["END"]);
  });

  it("defaults malformed link parameters instead of sending them to the host", () => {
    expect(readSourceAgreementDate("2026-02-30x", asOf)).toBe("2026-12-07");
    expect(readSourceAgreementDate("2026-11-30", asOf)).toBe("2026-11-30");
    expect(readSourceAgreementEventType("Depth")).toBe("Trade");
    expect(readSourceAgreementEventType("Quote")).toBe("Quote");
  });

  it("expresses a difference as a multiple of the tolerance it was judged against", () => {
    const row = { relativeDifferencePercent: 1.5, tolerancePercent: 0.5 } as SourceAgreementDisagreement;
    expect(toleranceMultiple(row)).toBeCloseTo(3, 10);
    expect(toleranceMultiple({ ...row, tolerancePercent: null })).toBeNull();
    expect(toleranceMultiple({ ...row, relativeDifferencePercent: undefined })).toBeNull();
  });
});
