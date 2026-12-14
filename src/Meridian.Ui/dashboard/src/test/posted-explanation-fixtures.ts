import type { PostedExplanationEntry, PostedPeriodComparison } from "@/lib/posted-period-comparison-api";

/** Explicitly synthetic, deterministic data shared by financial workflow and rendered-browser tests. */
export const POSTED_EXPLANATION_SCOPE = {
  bookId: "00000000-0000-0000-0000-000000000100",
  periodId: "00000000-0000-0000-0000-000000000012",
  baselinePeriodId: "00000000-0000-0000-0000-000000000011",
  fundProfileId: "synthetic-fund",
  accountKey: "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
  asOf: "2026-12-09T17:00:00+00:00",
  populationHash: "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
} as const;

export function postedExplanationFixture(): PostedPeriodComparison {
  const scope = POSTED_EXPLANATION_SCOPE;
  const priorJournalId = "00000000-0000-0000-0000-000000000900";
  const movements = [
    { activity: "CouponReceived", label: "Coupon receipts", amount: "2500", number: 1 },
    { activity: "SecuritySold", label: "Sale settlement", amount: "40000", number: 2 },
    { activity: "SecurityPurchased", label: "Purchase settlement", amount: "-70000", number: 3 },
    { activity: "CustodyFee", label: "Custody fees", amount: "-150", number: 4 },
    { activity: null, label: "Unclassified posted activity", amount: "350", number: 5 }
  ];
  const entries: PostedExplanationEntry[] = movements.map(item => {
    const journalEntryId = `00000000-0000-0000-0000-${String(900 + item.number).padStart(12, "0")}`;
    return {
      driverKey: item.activity ? `activity:${item.activity}` : "unclassified",
      journalEntryId, entryId: `00000000-0000-0000-0000-${String(1000 + item.number).padStart(12, "0")}`,
      periodId: scope.periodId, globalSequence: item.number + 1,
      recordedAtUtc: "2026-12-08T15:00:00+00:00", effectiveDate: "2026-12-08",
      description: `Synthetic ${item.label.toLowerCase()}`, activityType: item.activity, postingKind: "Originating",
      ruleId: item.activity ? "synthetic-cash-rule" : null, ruleVersion: item.activity ? "1" : null,
      sourceEventId: item.activity ? `00000000-0000-0000-0000-${String(2000 + item.number).padStart(12, "0")}` : null,
      sourceJournalEntryId: null, securityId: null, symbol: null, financialAccountId: "synthetic-usd-cash",
      priorAmount: "0", currentAmount: item.amount, change: item.amount,
      evidenceReferences: item.activity ? [{
        evidenceId: `synthetic-evidence-${item.number}`, uri: `evidence://synthetic/${item.number}`,
        kind: "Source", sourceSystem: "Synthetic custody fixture", sourceReference: `synthetic-record-${item.number}`,
        contentHash: `synthetic-content-hash-${item.number}`, retainedAtUtc: "2026-12-08T15:00:00+00:00",
        retainedBy: "synthetic-operator", reviewStatus: "NotReviewed", reviewedBy: null, reviewedAtUtc: null,
        effectiveDate: "2026-12-08", evidenceVersion: 1, subjectType: "journal-entry", subjectId: journalEntryId
      }] : []
    };
  });
  return {
    status: "Ready", reason: null, generatedAt: scope.asOf, asOf: scope.asOf,
    ledgerBookId: scope.bookId, fundProfileId: scope.fundProfileId, bookName: "Synthetic investment book",
    accountingBasis: "Primary", currency: "USD", accountingPolicyId: "synthetic-policy", accountingPolicyVersion: "1",
    current: { periodId: scope.periodId, label: "December 2026", periodStart: "2026-12-01", periodEnd: "2026-12-31",
      rangeStart: "2026-12-01", rangeEnd: "2026-12-09", isPartial: true, status: "Open" },
    baseline: { periodId: scope.baselinePeriodId, label: "November 2026", periodStart: "2026-11-01", periodEnd: "2026-11-30",
      rangeStart: "2026-11-01", rangeEnd: "2026-11-30", isPartial: false, status: "HardClosed" },
    lines: [{ accountKey: scope.accountKey, accountName: "Cash", accountType: "Asset", symbol: null,
      financialAccountId: "synthetic-usd-cash", securityId: null, currentDebit: "142850", currentCredit: "70150",
      currentBalance: "72700", priorDebit: "100000", priorCredit: "0", priorBalance: "100000",
      change: "-27300", percentChange: "-27.3", dimensions: null }],
    currentJournalIds: [priorJournalId, ...entries.map(entry => entry.journalEntryId)], baselineJournalIds: [priorJournalId],
    populationHash: scope.populationHash, dimensions: null, measure: "ClosingBalances",
    explanation: {
      status: "Incomplete", reason: "One retained posting has no supported activity classification.",
      engineVersion: "posted-balance-explanation-v2", accountKey: scope.accountKey, populationHash: scope.populationHash,
      explanationHash: "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc", measure: "ClosingBalances", priorBalance: "100000", currentBalance: "72700",
      change: "-27300", classifiedChange: "-27650", unclassifiedChange: "350", reconciliationResidual: "0",
      arithmeticReconciled: true, evidenceVerification: "NotPerformed", missingEvidenceCount: 1,
      unclassifiedEntryCount: 1, cancelledInheritedEntryCount: 1, totalEntryCount: entries.length,
      drivers: movements.map(item => ({ key: item.activity ? `activity:${item.activity}` : "unclassified",
        label: item.activity ?? "Unclassified posted activity", activityType: item.activity, isClassified: item.activity !== null,
        priorAmount: "0", currentAmount: item.amount, change: item.amount, entryCount: 1,
        missingEvidenceCount: item.activity === null ? 1 : 0 })),
      entries,
      limitations: ["Synthetic demonstration: every record and amount is invented for verification.",
        "Recorded activity metadata is a classification of posted entries, not established economic causation.",
        "Retained references have not been independently validated by this analysis. Open journal proof to inspect support."]
    }
  };
}

export function postedComparisonOnlyFixture(): PostedPeriodComparison {
  const result = postedExplanationFixture();
  delete result.explanation;
  return result;
}
