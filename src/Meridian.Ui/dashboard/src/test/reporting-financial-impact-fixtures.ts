import { publishedIncomeRun, restatedIncomeRun } from "@/test/reporting-income-comparison-fixtures";
import type {
  CorrectionSimulation, FinancialDependencies, FinancialMovement, FinancialSupport, ImpactRevision
} from "@/types/reporting-financial-impact";

export const journal = {
  ledgerBookId: "00000000-0000-4000-a000-000000000001",
  periodId: "00000000-0000-4000-a000-000000000002",
  journalEntryId: "00000000-0000-4000-a000-000000000003"
};
export const baseline = { ...publishedIncomeRun, templateId: "financial-statement-control-pack", runId: "prior", publicationLabel: "Originally published", grids: [] };
export const current = { ...restatedIncomeRun, templateId: baseline.templateId, runId: "revised", publicationLabel: "Restated published", restatementOfRunId: baseline.runId, grids: [] };
const input = {
  bookId: journal.ledgerBookId, periodStart: "2026-06-01T00:00:00Z", periodEnd: "2026-06-30T23:59:59Z",
  cutoff: "2026-06-30T23:59:59Z", methodology: "Controls v1", checkpointId: "checkpoint"
};
export const movement: FinancialMovement = {
  comparisonId: "f".repeat(64), explanationVersion: "statement-movement/v1", retainedAtUtc: "2026-07-05T10:00:00Z",
  baseline: { ...input, report: baseline }, current: { ...input, report: current },
  measure: { statement: "NAV", rowKey: "net-assets", label: "Book net assets", measure: "Total" },
  status: "Reconciled", baselineAmount: "9007199254740993.001", currentAmount: "9007199254740998.001",
  movement: "5", explainedAmount: "5", residualAmount: "0", warnings: [],
  differences: [{ dimension: "Currency", baseline: "USD", current: "USD", compatible: true, detail: "Same currency." }],
  contributions: [{
    contributionId: "part-1", sourceRunId: current.runId, journalEntryId: journal.journalEntryId,
    kind: "Adjustment", category: "Dividend income", ledgerEntryIds: ["line-42"], amount: "5"
  }]
};
export const support: FinancialSupport = {
  comparisonId: movement.comparisonId, contribution: movement.contributions[0],
  records: [{ journalEntryId: journal.journalEntryId, periodId: journal.periodId, entryId: "line-42",
    debit: "0", credit: "5", currency: "USD", account: "Dividend income", fxRateToFunctional: "1.002" }],
  evidenceReferences: ["import-evidence-1", "valuation-evidence-2", input.checkpointId]
};
export const dependencies: FinancialDependencies = {
  source: { kind: "Journal", id: journal.journalEntryId }, indexVersion: "financial-dependency/v1", populationHash: "scope",
  runs: [{ report: current, snapshotHash: "snapshot", confidence: "Exact", links: [{
    from: { kind: "Journal", id: journal.journalEntryId }, to: { kind: "Report", id: current.runId },
    relationship: "Included journal", potential: false
  }], gaps: [] }], gaps: ["Prior period evidence is incomplete."], relatedReportLines: []
};
export const preview: CorrectionSimulation = {
  simulationId: "a".repeat(64), methodVersion: "financial-correction/v1", status: "Current",
  proposal: { runId: current.runId, journalEntryId: journal.journalEntryId, operation: "ReplaceAmount", proposedAmount: "4.75", reason: "Withholding" },
  currency: "USD", periodId: journal.periodId, snapshotHash: "snapshot", populationHash: "scope", preparedBy: "maker",
  retainedAtUtc: "2026-07-06T09:00:00Z", authority: { checkpointHash: "source", periodVersion: 4, periodStatus: "HardClosed" },
  result: {
    postings: [{ role: "Original", account: "Cash", debit: "5", credit: "0", transactionCurrency: null,
      transactionDebit: null, transactionCredit: null, fxRateToFunctional: null }],
    effects: [{ statement: "NAV", label: "Book net assets", method: "Retained statements", confidence: "Exact",
      before: movement.currentAmount, after: "9007199254740997.751", change: "-0.25" }],
    issues: [{ area: "Investor", confidence: "Potential", detail: "Recompute the allocation." }],
    requiredActions: ["Obtain authority for a closed-period adjustment."]
  }
};
export const review: ImpactRevision = {
  impactId: "b".repeat(64), version: 1, previousHash: null, revisionHash: "revision-1", scope: { periodId: current.periodId },
  seriesId: "series", publication: { runId: current.runId, revision: 2, snapshotHash: "snapshot", manifestHash: "manifest",
    artifacts: [{ artifactId: "verified.pdf", artifactHash: "sha256", byteLength: 613 }] },
  correctionReference: "AJ-27", journalEntryId: journal.journalEntryId, simulationId: preview.simulationId,
  simulationRunId: current.runId, preparedBy: "maker", owner: "controller", requiredAction: "Review dividend",
  status: "Potential", decision: "Open", actor: "maker", atUtc: "2026-07-09T10:00:00Z", note: "Review dividend",
  evidenceReference: "evidence", replacementRunId: null, replacementSnapshotHash: null, replacementVersion: null, materiality: null
};
export const confirmation: ImpactRevision = { ...review, version: 2, revisionHash: "revision-2", previousHash: review.revisionHash,
  status: "Confirmed", decision: "Confirm", actor: "controller", note: "Verified evidence" };
