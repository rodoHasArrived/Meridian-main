import { describe, expect, it } from "vitest";
import type { ReconciliationBreakQueueItem } from "@/types";
import { inquiryCsv, inquiryFromBrokerCash, inquiryFromCase, inquiryText } from "./inquiry-pack";

const secret = "INTERNAL";
/** Every internal field carries the marker, so any leak shows. */
const item = {
  breakId: `${secret}-break`, runId: `${secret}-run`, strategyName: `${secret} strategy`, category: "CashMismatch", status: "InReview",
  variance: 25, varianceExact: "25", reason: `${secret} reason`, assignedTo: `${secret}-user`, reviewedBy: `${secret}-user`, reviewedAt: null,
  resolvedBy: null, resolvedAt: null, resolutionNote: `${secret} note`, detectedAt: "2026-05-31T12:00:00Z", lastUpdatedAt: "2026-05-31T12:00:00Z",
  fundAccountId: `${secret}-fund-account`, fundProfileId: `${secret}-fund`, ledgerBookId: `${secret}-book`, externalAccountId: "DU-99887766",
  explainabilitySummary: `${secret} summary`, recommendedAction: `${secret} action`, team: `${secret} team`,
  comments: [{ commentId: "c", authorId: `${secret}-user`, body: `${secret} comment` }],
  evidenceLinks: [`manual-journal://${secret}`], sourceReference: `${secret}-ref`, sourceImportId: `${secret}-import`,
  statementEvidence: {
    runId: `${secret}-run`, matchArtifactSha256: `${secret}-hash`,
    tolerancePolicy: { profileId: `${secret}-tolerance`, version: 1, effectiveDate: "2026-05-31", comparisonPolicyFingerprint: secret },
    match: {
      tier: "Candidate", explanation: `${secret} explanation`, confidence: null, amountMeasure: "Net amount", ruleIds: [`${secret}-rule`],
      sourceAllocations: [{ recordId: `${secret}-row`, evidenceReference: `${secret}-evidence`, instrument: "XYZ", recordDate: "2026-05-15",
        settlementDate: "2026-05-17", quantity: "0", amount: "-125.10", currency: "USD", transactionType: "FEE", externalTransactionId: "BRK-778" }],
      ledgerAllocations: [{ recordId: `${secret}-journal`, evidenceReference: `${secret}-evidence`, instrument: "XYZ", recordDate: "2026-05-16",
        settlementDate: null, quantity: "0", amount: "-100.10", currency: "USD", transactionType: "FEE", externalTransactionId: `${secret}-posting` }],
      residuals: [{ measure: "Net amount", unit: "USD", sourceTotal: "-125.10", ledgerTotal: "-100.10", residual: "-25.00", tolerance: "0" }]
    }
  }
} as unknown as ReconciliationBreakQueueItem;

describe("inquiry pack", () => {
  it("states what differs with exact amounts and their reference, and leaks nothing internal", () => {
    const pack = inquiryFromCase(item)!;
    const text = inquiryText(pack);
    const csv = inquiryCsv(pack);
    for (const output of [text, csv]) {
      expect(output).not.toContain(secret);
      expect(output).not.toContain("DU-99887766");
      expect(output).toContain("BRK-778");
      expect(output).toContain("2026-05-15");
      expect(output).toContain("-125.10");
      expect(output).toContain("-100.10");
      expect(output).toContain("-25.00");
    }
    expect(text).toContain("Account: …7766");
    expect(text).toContain("Please confirm the correct details");
    // Our own posting has no reference field at all: ours would mean nothing to them.
    expect(text.split("2. Our records")[1].split("Difference")[0]).not.toContain("reference");
    expect(csv.split("\n")[1]).toBe("Your statement,2026-05-15,2026-05-17,FEE,XYZ,,-125.10,USD,BRK-778");
  });

  it("omits an account number that is too short to mask", () => {
    const text = inquiryText(inquiryFromCase({ ...item, externalAccountId: "A12" })!);
    expect(text).not.toContain("A12");
    expect(text).toContain("add your account reference");
  });

  it("shows the statement's own amount, not our converted one, and states no difference across currencies", () => {
    const match = item.statementEvidence!.match;
    const converted = { ...item, statementEvidence: { ...item.statementEvidence!, match: { ...match, sourceAllocations: [{
      ...match.sourceAllocations[0], fxConversion: { fromCurrency: "EUR", toCurrency: "USD", sourceAmount: "-115.00", rate: "1.0878", rateDate: null, method: null, source: null }
    }] } } } as ReconciliationBreakQueueItem;
    const text = inquiryText(inquiryFromCase(converted)!);
    expect(text).toContain("-115.00 EUR");
    expect(text).not.toContain("-125.10");
    expect(text).not.toContain("Difference");
  });

  it("asks about a missing side without inventing a zero, and offers nothing without a comparison", () => {
    const match = item.statementEvidence!.match;
    const missing = inquiryFromCase({ ...item, statementEvidence: { ...item.statementEvidence!, match: { ...match, ledgerAllocations: [] } } })!;
    expect(missing.entries).toHaveLength(1);
    expect(missing.differences).toEqual([]);
    expect(missing.question).toContain("no entry that matches");
    expect(inquiryFromCase({ ...item, statementEvidence: null })).toBeNull();
  });

  const position = (quantity: string | null, extra = {}) => ({ recordId: `${secret}-row`, evidenceReference: secret, instrument: "SAP",
    recordDate: "2026-05-31", settlementDate: null, quantity, amount: null, currency: null, ...extra });
  const holding = (sourceAllocations: object[], ledgerAllocations: object[], residuals: object[]) => ({ ...item, statementEvidence: {
    ...item.statementEvidence!, match: { ...item.statementEvidence!.match, sourceAllocations, ledgerAllocations, residuals } } }) as ReconciliationBreakQueueItem;

  it("states a quantity difference even when the value was converted for comparison", () => {
    const pack = inquiryFromCase(holding(
      [position("105", { amount: "1080", currency: "USD", fxConversion: { fromCurrency: "EUR", toCurrency: "USD", sourceAmount: "1000", rate: "1.08", rateDate: null, method: null, source: null } })],
      [position("100")],
      [{ measure: "Quantity", unit: "units", sourceTotal: "105", ledgerTotal: "100", residual: "5", tolerance: "0" },
        { measure: "Market value", unit: "USD", sourceTotal: "1080", ledgerTotal: "1070", residual: "10", tolerance: "0" }]))!;
    const text = inquiryText(pack);
    expect(text).toContain("Quantity: 105\n   Amount: 1000 EUR");
    expect(text).toContain("Quantity: 100\n   Amount: not given");
    expect(text).toContain("Quantity: your statement minus our records: 5 units");
    expect(text).not.toContain("Market value");
    const csv = inquiryCsv(pack);
    expect(csv).toContain("SAP,105,1000,EUR,");
    expect(csv).toContain("Quantity: your statement minus our records,,,,,5,,units,");
  });

  it("states the quantity of a holding only one side shows, and none for cash", () => {
    expect(inquiryText(inquiryFromCase(holding([position("40")], [], []))!)).toContain("Quantity: 40");
    expect(inquiryText(inquiryFromCase(holding([], [position("40")], []))!)).toContain("Quantity: 40");
    expect(inquiryText(inquiryFromCase(item)!)).not.toContain("Quantity");
  });

  const leg = { transactionId: "BRK-1", activityType: "FEE", currency: "USD", amount: "-2", date: "2026-05-15" };
  it.each([
    ["StatementOnly", 1, /did not receive it in your account activity/],
    ["BrokerOnly", 2, /not on your statement/],
    ["Ambiguous", 1, /More than one entry shares/],
    ["Ambiguous", 2, /More than one entry shares/],
    ["OutsidePeriod", 1, /outside the period of the statement, so we did not compare it/],
    ["Unsupported", 1, /could not compare this entry/],
    ["Unsupported", 2, /could not compare this entry/],
    ["Unsupported", 3, /could not compare these two entries/],
    ["CurrencyMismatch", 3, /different currencies/],
    ["IdentityConflict", 3, /different type or instrument/],
    ["UnverifiedAmount", 3, /confirm the actual amount/],
    ["UnverifiedFee", 3, /amounts agree, .* confirm the fee/],
    ["UnverifiedType", 3, /amounts agree, .* confirm its type/],
    ["TimingDifference", 3, /amounts agree, but the dates differ/],
    ["FeeDiscrepancy", 3, /show different amounts/],
    ["AmountDifference", 3, /show different amounts/]
  ])("asks only what a %s finding (sides %i) supports", (classification, sides, expected) => {
    const differs = /AmountDifference|FeeDiscrepancy/.test(classification);
    const pack = inquiryFromBrokerCash({
      rowId: "row", classification, matchBasis: "", nextAction: "", brokerMinusStatement: sides === 3 ? differs ? "-1.25" : "0.00" : null,
      statement: sides & 1 ? leg : null, broker: sides & 2 ? leg : null
    });
    expect(pack.question).toMatch(expected);
    expect(pack.differences).toHaveLength(differs ? 1 : 0);
    if (!classification.endsWith("Only")) expect(pack.question).not.toMatch(/did not receive|not on your statement/);
  });

  it("neutralizes formulas and keeps line breaks inside their field", () => {
    const pack = inquiryFromBrokerCash({
      rowId: "row-secret", classification: "AmountDifference", matchBasis: "", nextAction: "", brokerMinusStatement: "-1.25", investigator: "analyst-secret",
      statement: { transactionId: "=HYPERLINK(\"http://x\")", activityType: "+FEE", currency: "USD", amount: "-2", date: "2026-05-15", symbol: "@SUM" },
      broker: { transactionId: "ref\nAccount: 123", activityType: "FEE", currency: "USD", amount: "-3.25", date: "2026-05-15" }
    });
    const csv = inquiryCsv(pack);
    expect(csv).toContain("\"'=HYPERLINK(\"\"http://x\"\")\"");
    expect(csv).toContain("'+FEE");
    expect(csv).toContain("'@SUM");
    expect(csv).toContain(",-2,USD,");
    expect(csv).not.toContain("secret");
    const text = inquiryText(pack);
    expect(text).toContain("Your reference: ref Account: 123");
    expect(text).toContain("Your account activity minus your statement: -1.25 USD");
    expect(text).not.toContain("secret");
  });
});
