import type { AccountingConfigurationStatus, AccountingConfigurationValidationIssue, PostingRule } from "@/types";

export type PostingRuleActivationStanding = "Activated" | "MatchesActivated" | "DiffersFromActivated" | "NoActivatedRevision";

/** The rule that produced a journal and whether it was activated (`PostingRuleEvidenceDto`). */
export interface PostingRuleEvidence {
  schemaVersion: number;
  ruleId: string;
  ruleVersion: string;
  ruleDefinitionDigest: string;
  configurationVersion: string;
  configurationStatus: AccountingConfigurationStatus;
  configurationUpdatedAtUtc: string;
  standing: PostingRuleActivationStanding;
  activatedConfigurationVersion: string | null;
  differencesFromActivated: string[];
  unactivatedRule?: PostingRule | null;
}

export type PostedJournalRuleLineageState = "RuleNotRecorded" | "DefinitionRetained" | "LabelOnly" | "DefinitionUnavailable";
export type PostedJournalRuleComparison = "NotCompared" | "Unchanged" | "Changed" | "Archived" | "Removed";

/** What a posted journal can prove about its posting rule (`PostedJournalRuleLineageDto`). */
export interface PostedJournalRuleLineage {
  journalEntryId: string;
  ledgerBookId: string;
  periodId: string;
  postedAtUtc: string;
  state: PostedJournalRuleLineageState;
  summary: string;
  ruleId: string | null;
  ruleVersion: string | null;
  evidence: PostingRuleEvidence | null;
  rule: PostingRule | null;
  ruleConfigurationVersion: string | null;
  currentComparison: PostedJournalRuleComparison;
  currentRuleVersion: string | null;
}

export interface AccountingConfigurationRevisionSummary {
  configurationVersion: string;
  activatedAtUtc: string;
}

export type AccountingScenarioImpactKind =
  | "Unchanged" | "RuleSelectionChanged" | "JournalChanged" | "NewlyBlocked"
  | "NewlyPostable" | "BlockedInBoth" | "AccountMappingChanged";

export interface AccountingScenarioLineDifference {
  accountPath: string;
  side: "Debit" | "Credit";
  currency: string;
  /** Null means that configuration posts no such line; it is not zero. */
  baselineAmount: number | null;
  candidateAmount: number | null;
}

export interface AccountingScenarioImpact {
  scenarioId: string;
  displayName: string;
  impact: AccountingScenarioImpactKind;
  baselineSelectedRuleId: string | null;
  baselineSelectedRuleVersion: string | null;
  baselineBlockingIssueCodes: string[];
  candidateSelectedRuleId: string | null;
  candidateSelectedRuleVersion: string | null;
  candidateBlockingIssueCodes: string[];
  lineDifferences: AccountingScenarioLineDifference[];
  affectedAccountMappings: { accountPath: string; baselineAccountType: string | null; candidateAccountType: string | null }[];
}

/** Read-only comparison of the saved configuration with an activated one (`AccountingConfigurationImpactDto`). */
export interface AccountingConfigurationImpact {
  baseline: AccountingConfigurationRevisionSummary | null;
  candidateMatchesBaseline: boolean;
  ruleChanges: { ruleId: string; change: string; baselineRuleVersion: string | null; candidateRuleVersion: string | null }[];
  scenarios: AccountingScenarioImpact[];
  issues: AccountingConfigurationValidationIssue[];
}
