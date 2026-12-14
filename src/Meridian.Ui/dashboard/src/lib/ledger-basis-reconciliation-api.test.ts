import { validateLedgerBasisReconciliation } from "./ledger-basis-reconciliation-api";
import { measurementFixture } from "@/test/ledger-basis-reconciliation-fixtures";

const query = { bookId: "BOOK-A", comparisonBookId: "book-b", asOf: "2026-06-30T23:59:59Z" };

describe("validateLedgerBasisReconciliation", () => {
  it("accepts an exactly reconciling result for the requested books, ignoring id case", () => {
    expect(validateLedgerBasisReconciliation(measurementFixture(), query).status).toBe("Explained");
  });

  it("refuses a response for a different comparison book", () => {
    const result = measurementFixture();
    result.comparison = { ...result.comparison, ledgerBookId: "book-c" };
    expect(() => validateLedgerBasisReconciliation(result, query)).toThrow("does not match the selected ledger books");
  });

  it("refuses a response for a different cutoff", () => {
    expect(() => validateLedgerBasisReconciliation({ ...measurementFixture(), asOf: "2026-06-29T00:00:00Z" }, query)).toThrow("cutoff");
  });

  it("refuses a bridge whose steps do not add up to the comparison total", () => {
    const result = measurementFixture();
    result.bridge[0] = { ...result.bridge[0], recognitionOrTiming: "9" };
    expect(() => validateLedgerBasisReconciliation(result, query)).toThrow("Assets bridge does not reconcile");
  });

  it("refuses a line whose residual was dropped to make it look explained", () => {
    const result = measurementFixture();
    result.lines[1] = { ...result.lines[1], explained: "9" };
    expect(() => validateLedgerBasisReconciliation(result, query)).toThrow("Assets:Investments");
  });

  it("refuses amounts that were sent as binary numbers", () => {
    const result = measurementFixture();
    (result.lines[1] as unknown as { difference: number }).difference = 10;
    expect(() => validateLedgerBasisReconciliation(result, query)).toThrow();
  });

  it("refuses figures on a result that compared no amounts", () => {
    expect(() => validateLedgerBasisReconciliation({ ...measurementFixture(), status: "Incompatible", contentHash: null }, query))
      .toThrow("must not carry figures");
  });
});
