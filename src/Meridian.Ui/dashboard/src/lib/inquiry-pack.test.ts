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
    expect(csv.split("\n")[1]).toBe("Your statement,2026-05-15,2026-05-17,FEE,XYZ,-125.10,USD,BRK-778");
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
