import type { IncomeComparison, IncomeComparisonRun } from "@/types/reporting-income-comparison";

export interface FinancialMeasure {
  statement: string;
  rowKey: string;
  measure: string;
  label: string;
}

export interface FinancialMovementRequest extends Omit<FinancialMeasure, "label"> {
  baselineRunId: string;
  currentRunId: string;
}

export interface FinancialMovementRun {
  report: IncomeComparisonRun;
  bookId: string;
  periodStart: string;
  periodEnd: string;
  cutoff: string;
  methodology: string;
  checkpointId: string;
}

export interface FinancialContribution {
  contributionId: string;
  kind: string;
  category: string;
  sourceRunId: string;
  journalEntryId: string;
  ledgerEntryIds: string[];
  amount: string;
}

export interface FinancialMovement extends Pick<IncomeComparison, "comparisonId" | "explanationVersion" |
  "retainedAtUtc" | "movement" | "explainedAmount" | "residualAmount" | "differences" | "warnings"> {
  baseline: FinancialMovementRun;
  current: FinancialMovementRun;
  measure: FinancialMeasure;
  status: "Reconciled" | "Unexplained" | "Incompatible";
  baselineAmount: string;
  currentAmount: string;
  contributions: FinancialContribution[];
}

export interface FinancialSupport {
  comparisonId: string;
  contribution: FinancialContribution;
  records: Record<string, string>[];
  evidenceReferences: string[];
}

export interface JournalIdentity {
  ledgerBookId: string;
  periodId: string;
  journalEntryId: string;
}

export interface JournalCandidates {
  reports: IncomeComparisonRun[];
  canPreview: boolean;
  canRegister: boolean;
}

export interface FinancialReference { kind: string; id: string }
export interface FinancialDependencies {
  source: FinancialReference;
  indexVersion: string;
  populationHash: string;
  runs: {
    report: IncomeComparisonRun;
    snapshotHash: string | null;
    confidence: string;
    links: { from: FinancialReference; to: FinancialReference; relationship: string; potential: boolean }[];
    gaps: string[];
  }[];
  gaps: string[];
  relatedReportLines: { reportId: string; version: number; period: string; lineKey: string; evidenceId: string }[];
}

export interface CorrectionProposal {
  runId: string;
  journalEntryId: string;
  operation: "Reverse" | "ReplaceAmount" | "SalePrice" | "ShortCoverCost" | "Amortization";
  proposedAmount: string | null;
  reason: string;
}

export interface CorrectionSimulation {
  simulationId: string;
  methodVersion: string;
  retainedAtUtc: string;
  preparedBy: string;
  proposal: CorrectionProposal;
  currency: string;
  periodId: string;
  snapshotHash: string;
  populationHash: string;
  authority: { checkpointHash: string | null; periodVersion: number | null; periodStatus: string };
  status: string;
  result: {
    postings: {
      role: string;
      account: string;
      debit: string;
      credit: string;
      transactionCurrency: string | null;
      transactionDebit: string | null;
      transactionCredit: string | null;
      fxRateToFunctional: string | null;
    }[];
    effects: { statement: string; label: string; method: string; confidence: string; before: string; after: string; change: string }[];
    issues: { area: string; confidence: string; detail: string }[];
    requiredActions: string[];
  };
}

export interface ImpactRegistration {
  simulationId: string;
  correctionReference: string;
  owner: string;
  requiredAction: string;
}

export interface ImpactRevision extends ImpactRegistration {
  impactId: string;
  version: number;
  previousHash: string | null;
  revisionHash: string;
  scope: { periodId: string };
  seriesId: string;
  publication: {
    runId: string;
    revision: number;
    snapshotHash: string;
    manifestHash: string;
    artifacts: { artifactId: string; artifactHash: string; byteLength: number }[];
  };
  journalEntryId: string;
  simulationRunId: string;
  preparedBy: string;
  status: string;
  decision: string;
  actor: string;
  atUtc: string;
  note: string;
  evidenceReference: string;
  replacementRunId: string | null;
  replacementSnapshotHash: string | null;
  replacementVersion: number | null;
  materiality: { policyId: string; version: string; policyHash: string; outcome: string; currency: string } | null;
}

export interface ImpactDecision {
  runId: string;
  impactId: string;
  expectedVersion: number;
  decision: string;
  note: string;
  replacementRunId?: string;
  simulationId?: string;
}

export interface ImpactRegister {
  history: ImpactRevision[];
  actions: { impactId: string; expectedVersion: number; decisions: string[] }[];
}
