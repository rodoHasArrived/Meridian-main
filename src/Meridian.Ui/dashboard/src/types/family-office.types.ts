/**
 * Family-office read-model types.
 *
 * Mirrors `Meridian.Ui.Shared.Contracts.FamilyOfficeContracts` (camelCase on the
 * wire, nulls omitted). Kept in a dedicated module rather than the shared
 * `@/types` barrel so the consolidated-household surface can grow without
 * inflating the central types file.
 */

import type { PerformanceReturnFigure } from "@/types/private-capital-performance";

/** Source document, packet, or operator route backing a family-office value. */
export interface FamilyOfficeEvidenceLink {
  evidenceId: string;
  sourceSystem: string;
  sourceDocumentId?: string | null;
  label: string;
  evidenceType: string;
  route?: string | null;
  capturedAtUtc?: string | null;
  asOfDate?: string | null;
  valuationDate?: string | null;
  completenessStatus?: string | null;
}

/** Household balances held in one currency other than the base currency, in that currency. */
export interface FamilyCurrencyBalance {
  currency: string;
  accountCount: number;
  cashAndEquivalents: number;
  marketableSecurities: number;
  accruedIncome: number;
  liabilities: number;
}

/**
 * Consolidated family balance sheet with the evidence fields retained for review. Totals cover
 * `baseCurrency` only; other currencies are listed in `otherCurrencyBalances`, unconverted.
 */
export interface FamilyBalanceSheet {
  familyOfficeId: string;
  baseCurrency: string;
  totalAssets: number;
  totalLiabilities: number;
  netWorth: number;
  liquidAssets: number;
  marketableSecurities: number;
  privateAssets: number;
  realAssets: number;
  cashAndEquivalents: number;
  unfundedCommitments: number;
  sourceSystem: string;
  sourceDocumentId?: string | null;
  asOfDate: string;
  valuationDate?: string | null;
  evidenceCompleteness: string;
  reconciliationStatus: string;
  lastReviewedBy?: string | null;
  lastReviewedAtUtc?: string | null;
  otherCurrencyBalances?: FamilyCurrencyBalance[] | null;
}

/** Legal, trust, fund, household, or operating entity in the family structure. */
export interface FamilyEntity {
  entityId: string;
  displayName: string;
  entityType: string;
  jurisdiction?: string | null;
  taxResidency?: string | null;
  baseCurrency: string;
  parentEntityId?: string | null;
  ownershipPercent?: number | null;
  isOperatingEntity: boolean;
  evidenceLinks: FamilyOfficeEvidenceLink[];
}

export interface FamilyOwnershipNode {
  nodeId: string;
  displayName: string;
  nodeType: string;
  entityId?: string | null;
  jurisdiction?: string | null;
  currency?: string | null;
}

export interface FamilyOwnershipEdge {
  notes?: string | null;
  edgeId: string;
  sourceNodeId: string;
  targetNodeId: string;
  relationshipType: string;
  ownershipPercent?: number | null;
  effectiveFrom?: string | null;
  effectiveTo?: string | null;
  sourceDocumentId?: string | null;
}

export interface FamilyOwnershipGraph {
  asOfDate: string;
  nodes: FamilyOwnershipNode[];
  edges: FamilyOwnershipEdge[];
  evidenceLinks: FamilyOfficeEvidenceLink[];
}

export interface FamilyAccountSummary {
  accountId: string;
  entityId: string;
  displayName: string;
  accountType: string;
  custodian?: string | null;
  providerAccountId?: string | null;
  currency: string;
  cashBalance: number;
  marketValue: number;
  accruedIncome: number;
  totalEquity: number;
  sourceSystem: string;
  sourceDocumentId?: string | null;
  asOfDate: string;
  valuationDate?: string | null;
  evidenceCompleteness: string;
  reconciliationStatus: string;
  lastReviewedBy?: string | null;
  lastReviewedAtUtc?: string | null;
}

/** Whether one visible account counts in the household totals, and why. */
export interface FamilyAccountCoverage {
  accountId: string;
  displayName: string;
  ownerEntityId?: string | null;
  ownerName?: string | null;
  custodian?: string | null;
  currency?: string | null;
  /** Included, Stale, CashOnly, Missing, ComparisonOnly, OtherCurrency, CurrencyUnknown, DuplicateLink, Unassigned, or Paper. */
  state: string;
  isInTotal: boolean;
  isStale: boolean;
  sourceSystem?: string | null;
  asOfDate?: string | null;
  reconciliationStatus: string;
  reason?: string | null;
  nextAction?: string | null;
  /** Date and StatementTieOutStatus of the last recorded statement check; absent when none was recorded. */
  statementCheckDate?: string | null;
  statementCheckStatus?: string | null;
}

export interface FamilyAssetSummary {
  assetId: string;
  entityId: string;
  accountId?: string | null;
  displayName: string;
  assetClass: string;
  symbol?: string | null;
  currency: string;
  quantity: number;
  /** Absent when the source reported no usable value; unknown is not zero. */
  marketValue?: number | null;
  /** Absent when the source retained no cost; unknown is not zero. */
  costBasis?: number | null;
  unrealizedGainLoss?: number | null;
  /** Absent for holdings outside the base currency. */
  percentOfNetWorth?: number | null;
  sourceSystem: string;
  sourceDocumentId?: string | null;
  asOfDate: string;
  valuationDate?: string | null;
  evidenceCompleteness: string;
  reconciliationStatus: string;
  lastReviewedBy?: string | null;
  lastReviewedAtUtc?: string | null;
  /** Interest earned but not yet paid. Part of net worth and not of the market value. */
  accruedInterest?: number | null;
}

/** Asset carried at a valuation mark rather than an exchange price. */
export interface PrivateAssetSummary {
  /** Current, Stale, NoValuation or DocumentUnavailable. `currentValue` is a value only for the first two. */
  valuationState?: string | null;
  isInTotal?: boolean;
  valuationAgeDays?: number | null;
  privateAssetId: string;
  entityId: string;
  displayName: string;
  assetType: string;
  currency: string;
  currentValue: number;
  commitmentAmount?: number | null;
  calledCapital?: number | null;
  distributedCapital?: number | null;
  valuationMethod?: string | null;
  sourceSystem: string;
  sourceDocumentId?: string | null;
  asOfDate: string;
  valuationDate?: string | null;
  evidenceCompleteness: string;
  reconciliationStatus: string;
  lastReviewedBy?: string | null;
  lastReviewedAtUtc?: string | null;
}

export interface CapitalCommitment {
  commitmentId: string;
  entityId: string;
  vehicleName: string;
  strategy: string;
  currency: string;
  commitmentAmount: number;
  calledAmount: number;
  unfundedAmount: number;
  distributedAmount: number;
  currentNav: number;
  vintageYear?: number | null;
  sourceSystem: string;
  sourceDocumentId?: string | null;
  asOfDate: string;
  valuationDate?: string | null;
  evidenceCompleteness: string;
  reconciliationStatus: string;
  lastReviewedBy?: string | null;
  lastReviewedAtUtc?: string | null;
  /** False means numeric legacy fields are unavailable placeholders, never genuine zero balances. */
  balancesAvailable?: boolean;
  balanceStatus?: "Retained" | "Provisional" | "Settled" | "Unavailable" | string;
  snapshotId?: string | null;
  sourceRevision?: number | null;
  sourceContentSha256?: string | null;
  recordedAtUtc?: string | null;
  exactBalances?: {
    commitmentAmount: string;
    calledAmount: string;
    unfundedAmount: string;
    distributedAmount: string;
    currentNav: string;
  } | null;
}

export interface CapitalActivity {
  activityId: string;
  commitmentId: string;
  entityId: string;
  activityType: string;
  currency: string;
  amount: number;
  effectiveDate: string;
  noticeDate?: string | null;
  dueDate?: string | null;
  status: string;
  sourceSystem: string;
  sourceDocumentId?: string | null;
  asOfDate: string;
  valuationDate?: string | null;
  evidenceCompleteness: string;
  reconciliationStatus: string;
  lastReviewedBy?: string | null;
  lastReviewedAtUtc?: string | null;
}

/** Whether the family-office workspace can be trusted for decisions. */
export interface FamilyOfficeReadiness {
  status: string;
  evidenceCompleteness: string;
  reconciliationStatus: string;
  openExceptionCount: number;
  itemsNeedingReviewCount: number;
  generatedAtUtc: string;
  lastReviewedBy?: string | null;
  lastReviewedAtUtc?: string | null;
  blockers: string[];
  evidenceLinks: FamilyOfficeEvidenceLink[];
}

export interface FamilyOfficeOverview {
  accountCoverage?: FamilyAccountCoverage[] | null;
  availableClients?: Array<{ clientId: string; displayName: string }>;
  familyOfficeId: string;
  displayName: string;
  baseCurrency: string;
  asOfDate: string;
  balanceSheet: FamilyBalanceSheet;
  entities: FamilyEntity[];
  ownershipGraph: FamilyOwnershipGraph;
  accounts: FamilyAccountSummary[];
  publicAssets: FamilyAssetSummary[];
  privateAssets: PrivateAssetSummary[];
  capitalCommitments: CapitalCommitment[];
  recentCapitalActivity: CapitalActivity[];
  readiness: FamilyOfficeReadiness;
  evidenceLinks: FamilyOfficeEvidenceLink[];
}

/** Empty and degraded guidance shared by the narrower family-office reads. */
export interface FamilyOfficeEndpointState {
  isEmpty: boolean;
  emptyStateGuidance?: string | null;
  warnings: string[];
  generatedAtUtc: string;
}

export interface FamilyOfficeBalanceSheetResponse {
  balanceSheet: FamilyBalanceSheet;
  state: FamilyOfficeEndpointState;
}

export interface FamilyOfficeEntitiesResponse {
  entities: FamilyEntity[];
  state: FamilyOfficeEndpointState;
}

export interface FamilyOfficeOwnershipGraphResponse {
  ownershipGraph: FamilyOwnershipGraph;
  state: FamilyOfficeEndpointState;
}

/** Counts and inclusive dates for a single issue among the measured cash rows. */
export interface FamilyTransferReview {
  reason: string;
  count: number;
  firstDate: string;
  lastDate: string;
}

/** Return of one group of accounts. `figures` is empty when no period can be measured. */
export interface FamilyReturnScope {
  transferReview?: FamilyTransferReview[];
  scopeKind: "Total" | "Entity" | "Account" | string;
  scopeId: string;
  displayName: string;
  accountCount: number;
  currency: string;
  periodStart?: string | null;
  periodEnd?: string | null;
  openingValue?: number | null;
  closingValue?: number | null;
  /** Money paid in less money taken out, without transfers inside the group. */
  netPaidIn?: number | null;
  figures: PerformanceReturnFigure[];
  missingHistory: string[];
  notes: string[];
}

export interface FamilyReturns {
  familyOfficeId: string;
  displayName: string;
  baseCurrency: string;
  scopes: FamilyReturnScope[];
  notes: string[];
  generatedAtUtc: string;
}
