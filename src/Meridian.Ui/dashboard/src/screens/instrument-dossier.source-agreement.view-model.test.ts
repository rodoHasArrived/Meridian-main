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

  it("falls back to a ticker primary identifier but never to a non-ticker identifier", () => {
    expect(marketDataTickers(null, entry("Ticker", "msft"), asOf)).toEqual([{ value: "MSFT", provenance: "Security Master primary identifier (ticker)" }]);
    expect(marketDataTickers(null, entry("Cusip", "594918104"), asOf)).toEqual([]);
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
