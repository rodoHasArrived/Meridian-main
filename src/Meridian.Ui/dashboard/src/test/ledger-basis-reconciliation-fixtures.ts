import type { LedgerBasisReconciliation } from "@/lib/ledger-basis-reconciliation-api";

/** Fixture B: Book A carries the investment at 100, Book B measures it at 110 (hypothetical policies). */
export function measurementFixture(): LedgerBasisReconciliation {
  return {
    status: "Explained", reason: null, asOf: "2026-06-30T23:59:59+00:00", functionalCurrency: "USD",
    primary: { ledgerBookId: "book-a", displayName: "Fund primary", accountingBasis: "Primary", accountingPolicyId: "synthetic-policy", accountingPolicyVersion: "v1", baseCurrency: "USD", journalCount: 1, postedPolicies: [{ accountingPolicyId: "synthetic-policy", accountingPolicyVersion: "v1", journalCount: 1 }] },
    comparison: { ledgerBookId: "book-b", displayName: "Fund GAAP", accountingBasis: "Gaap", accountingPolicyId: "synthetic-policy", accountingPolicyVersion: "v2", baseCurrency: "USD", journalCount: 2, postedPolicies: [{ accountingPolicyId: "synthetic-policy", accountingPolicyVersion: "v1", journalCount: 2 }] },
    lines: [
      { accountName: "Assets:Cash", accountType: "Asset", symbol: null, securityId: null, financialAccountId: null, postedInPrimary: true, postedInComparison: true, primaryBalance: "-100", comparisonBalance: "-100", difference: "0", explained: "0", unexplainedResidual: "0", attributions: [] },
      { accountName: "Assets:Investments", accountType: "Asset", symbol: null, securityId: null, financialAccountId: null, postedInPrimary: true, postedInComparison: true, primaryBalance: "100", comparisonBalance: "110", difference: "10", explained: "10", unexplainedResidual: "0",
        attributions: [{ kind: "RecognitionOrTiming", eventKeyKind: "SourceEvent", eventKey: "event-2", primaryAmount: "0", comparisonAmount: "10", difference: "10", primaryJournalEntryIds: [], comparisonJournalEntryIds: ["journal-3"] }] },
      { accountName: "Revenue:UnrealizedGain", accountType: "Revenue", symbol: null, securityId: null, financialAccountId: null, postedInPrimary: false, postedInComparison: true, primaryBalance: "0", comparisonBalance: "10", difference: "10", explained: "10", unexplainedResidual: "0",
        attributions: [{ kind: "RecognitionOrTiming", eventKeyKind: "SourceEvent", eventKey: "event-2", primaryAmount: "0", comparisonAmount: "10", difference: "10", primaryJournalEntryIds: [], comparisonJournalEntryIds: ["journal-3"] }] }
    ],
    bridge: [
      { section: "Assets", accountCount: 2, primaryTotal: "0", measurement: "0", classification: "0", recognitionOrTiming: "10", notRecognized: "0", awaitingPosting: "0", periodClose: "0", unexplainedResidual: "0", comparisonTotal: "10", difference: "10" },
      { section: "Revenue", accountCount: 1, primaryTotal: "0", measurement: "0", classification: "0", recognitionOrTiming: "10", notRecognized: "0", awaitingPosting: "0", periodClose: "0", unexplainedResidual: "0", comparisonTotal: "10", difference: "10" },
      { section: "NetAssets", accountCount: 2, primaryTotal: "0", measurement: "0", classification: "0", recognitionOrTiming: "10", notRecognized: "0", awaitingPosting: "0", periodClose: "0", unexplainedResidual: "0", comparisonTotal: "10", difference: "10" }
    ],
    economicEvents: [], contentHash: "a".repeat(64), methodology: "ledger-basis-reconciliation-v2",
    accountsWithDifference: 2, accountsWithUnexplainedResidual: 0, eventsAwaitingPosting: 0
  };
}

/** The same 10 difference, settled by Book A's declaration: required there but not posted, or outside its policy. */
export function settledFixture(kind: "NotRecognized" | "AwaitingPosting"): LedgerBasisReconciliation {
  const result = measurementFixture();
  for (const line of result.lines) {
    line.attributions = line.attributions.map((attribution) => ({ ...attribution, kind, eventType: "synthetic.fair-value-mark", accountingDate: "2026-06-30" }));
  }
  result.bridge = result.bridge.map((section) => ({ ...section, recognitionOrTiming: "0", [kind === "NotRecognized" ? "notRecognized" : "awaitingPosting"]: "10" }));
  result.eventsAwaitingPosting = kind === "AwaitingPosting" ? 1 : 0;
  return result;
}
