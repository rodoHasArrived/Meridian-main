import { validateLedgerBasisReconciliation } from "./ledger-basis-reconciliation-api";
import { measurementFixture, settledFixture } from "@/test/ledger-basis-reconciliation-fixtures";

const query = { bookId: "BOOK-A", comparisonBookId: "book-b", asOf: "2026-06-30T23:59:59Z" };

describe("validateLedgerBasisReconciliation", () => {
  it("accepts an exactly reconciling result for the requested books, ignoring id case", () => {
    expect(validateLedgerBasisReconciliation(measurementFixture(), query).status).toBe("Explained");
  });

  it("rejects a different currency, missing sections, duplicate totals and unrelated but balanced totals", () => {
    const result = measurementFixture();
    const [assets, ...rest] = result.bridge;
    for (const bridge of [[], [assets, assets, ...rest], [{ ...assets, primaryTotal: "5", comparisonTotal: "15" }, ...rest]]) {
      expect(() => validateLedgerBasisReconciliation({ ...result, bridge }, query)).toThrow("bridge");
    }
    expect(() => validateLedgerBasisReconciliation({ ...result, functionalCurrency: "EUR" }, query)).toThrow("currency");
  });

  it("rejects missing attributions and a residual falsely marked as explained", () => {
    const result = measurementFixture();
    const line = result.lines[1];
    line.attributions = [];
    expect(() => validateLedgerBasisReconciliation(result, query)).toThrow("Assets:Investments");
    line.explained = "0";
    line.unexplainedResidual = "10";
    line.attributions = [{ ...measurementFixture().lines[1].attributions[0], kind: "Unattributed" }];
    result.accountsWithUnexplainedResidual = 1;
    expect(() => validateLedgerBasisReconciliation(result, query)).toThrow("status");
  });

  it("accepts settled differences and refuses a wrong step or a wrong count of missing postings", () => {
    expect(validateLedgerBasisReconciliation(settledFixture("NotRecognized"), query).bridge[0].notRecognized).toBe("10");
    const result = settledFixture("AwaitingPosting");
    expect(validateLedgerBasisReconciliation(result, query).eventsAwaitingPosting).toBe(1);
    expect(() => validateLedgerBasisReconciliation({ ...result, eventsAwaitingPosting: 0 }, query)).toThrow("awaiting posting");
    const moved = result.bridge.map((section) => ({ ...section, awaitingPosting: "0", periodClose: "10" }));
    expect(() => validateLedgerBasisReconciliation({ ...result, bridge: moved }, query)).toThrow("bridge");
  });

  it("subtracts liabilities when checking net assets", () => {
    const result = measurementFixture();
    result.lines[2].accountType = "Liability";
    result.bridge[1].section = "Liabilities";
    result.bridge[2] = { ...result.bridge[2], accountCount: 3, comparisonTotal: "0", recognitionOrTiming: "0", difference: "0" };
    expect(validateLedgerBasisReconciliation(result, query).bridge[2].comparisonTotal).toBe("0");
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
