// Client for the account-activity exchange (/api/portfolio/activity-exchange). Profiles, stages and
// the activity register are retained evidence, so reads never fall back to development fixtures.
// `retainAccountActivityStage` appends source observations to the register; nothing here posts.
import { apiGetBlob, apiGetJson, apiPostFileBody, apiPostJson, apiPutJson, type ApiRequestOptions } from "@/lib/api/http-client";
import type { ExchangeIdentityLine, HoldingsDiagnostic, HoldingsReconciliationStatus, HoldingsStageStatus } from "@/lib/api/holdings-migration.api";
import {
  activityExchangeDraftsAcceptEndpoint,
  activityExchangeDraftsPreviewEndpoint,
  activityExchangeJournalPreviewEndpoint,
  activityExchangeProfileEndpoint,
  activityExchangeProfilesEndpoint,
  activityExchangeRegisterExportEndpoint,
  activityExchangeRollForwardEndpoint,
  activityExchangeStageEndpoint,
  activityExchangeStageExportEndpoint,
  activityExchangeStageRetainEndpoint,
  activityExchangeStageRetentionEndpoint,
  activityExchangeStagesEndpoint,
  activityExchangeStageUploadEndpoint,
  holdingsMigrationStagesEndpoint,
  type ActivityCashDateBasis,
  type ActivityStageExport,
  type ExchangeIdentityBasis,
  type RollForwardActivitySource
} from "@/lib/workstation-endpoints";
import type { AccountingBasisKind } from "@/types";

export type { ActivityCashDateBasis, ActivityStageExport, ExchangeIdentityBasis, RollForwardActivitySource };

/** The canonical v1 profile the server always provides; it reads files already in Meridian's activity format. */
export const CANONICAL_ACTIVITY_PROFILE_ID = "meridian-account-activity-v1";
/** The built-in profile for OFX and QFX statements. */
export const OFX_ACTIVITY_PROFILE_ID = "meridian-account-activity-ofx-v1";

export type ActivityCashSign = "InflowPositive" | "OutflowPositive" | "UnsignedByActivityType";

export interface AccountActivityProfile {
  profileId: string;
  sourceSystem: string;
  columns: Record<string, string>;
  /** Null is sent when the operator has not chosen; the server refuses it, because there is no default. */
  cashSign: ActivityCashSign | null;
  dateFormat: string;
  decimalConvention: "Point" | "Comma";
  constants?: Record<string, string> | null;
  activityTypeValues?: Record<string, string> | null;
  delimiter: string;
}

export interface AccountActivityProfileRecord {
  profile: AccountActivityProfile;
  revision: number;
  profileHash: string;
  savedBy: string;
  savedAtUtc: string;
}

export interface AccountActivityProfileList {
  profiles: AccountActivityProfileRecord[];
  unreadable: number;
}

export type ActivityType =
  | "Buy" | "Sell" | "Dividend" | "Interest" | "Fee" | "Deposit" | "Withdrawal" | "TransferIn" | "TransferOut" | "LoanRepayment" | "CorporateAction";
export type ActivityRowDisposition = "Accepted" | "Rejected" | "Duplicate" | "Superseded";
export type ActivityClassification = "New" | "Unchanged" | "Revision" | "Conflict" | "Stale" | "Cancelled";
export type ActivityStageStatus = "Ready" | "ReadyWithExclusions" | "Blocked";

export interface ActivityComponent {
  componentId: string;
  amount: number | null;
  currency: string | null;
  sourceField: string;
  sourceTransactionId: string | null;
  sourceRevision: number;
}

export interface ActivityJournalLine {
  lineId: string;
  accountPath: string;
  side: "Debit" | "Credit";
  amount: number;
  currency: string;
  description?: string | null;
  economicComponentId?: string | null;
}

export interface ActivityJournalPreview {
  classification: string;
  ruleId: string;
  cash: ActivityComponent;
  components: ActivityComponent[];
  remainingCashDifference: number | null;
  reviewReason: string | null;
  journalLines: ActivityJournalLine[];
}

export interface StagedActivityRow {
  rowNumber: number;
  disposition: ActivityRowDisposition;
  classification: ActivityClassification | null;
  activityType: ActivityType | null;
  accountId: string | null;
  tradeDate: string | null;
  settlementDate: string | null;
  instrumentIdType: string | null;
  instrumentId: string | null;
  quantity: number | null;
  price: number | null;
  grossAmount: number | null;
  fees: number | null;
  netCashAmount: number | null;
  currency: string | null;
  sourceTransactionId: string | null;
  sourceRevision: number;
  supersedesContentHash: string | null;
  sourceValues: string[];
  /** Corporate-action ratio: every splitFrom units became splitTo. */
  splitFrom?: number;
  splitTo?: number;
  journalPreview?: ActivityJournalPreview | null;
}

/** A retained transaction that a later file covering its date does not list. */
export interface RetainedActivityNotInFile {
  sourceTransactionId: string;
  sourceRevision: number;
  activityType: ActivityType;
  tradeDate: string;
  instrumentIdType: string | null;
  instrumentId: string | null;
  quantity: number | null;
  netCashAmount: number | null;
  currency: string;
}

export interface ActivityCurrencyTotals {
  currency: string;
  cashRows: number;
  inflows: number;
  outflows: number;
  netCash: number;
  knownFees: number;
  unknownFeeRows: number;
}

export interface AccountActivityStageSummary {
  stageId: string;
  profileId: string;
  profileRevision: number;
  sourceSystem: string;
  sourceFileName: string;
  accountId: string | null;
  firstTradeDate: string | null;
  lastTradeDate: string | null;
  stagedBy: string;
  stagedAtUtc: string;
  status: ActivityStageStatus;
}

export interface AccountActivityStage extends AccountActivityStageSummary {
  stageHash: string;
  sourceBytes: number;
  registerEntries: number;
  historyClaim: string;
  sourceHeaders: string[];
  unmappedColumns: string[];
  rows: StagedActivityRow[];
  diagnostics: HoldingsDiagnostic[];
  notInFile?: RetainedActivityNotInFile[];
  controlTotals: {
    rows: number;
    rowsByType: Record<string, number>;
    currencies: ActivityCurrencyTotals[];
    instruments: { instrumentKey: string; quantityIn: number; quantityOut: number; netQuantity: number }[];
  };
}

export interface RetainedStageList<T> {
  stages: T[];
  truncated: boolean;
  unreadable: number;
}

export interface HoldingsStageSummary {
  stageId: string;
  profileId: string;
  profileRevision: number;
  sourceSystem: string;
  sourceFileName: string;
  accountId: string | null;
  asOfDate: string | null;
  stagedBy: string;
  stagedAtUtc: string;
  status: HoldingsStageStatus;
}

export interface AccountActivityRetentionReceipt {
  stageId: string;
  stageHash: string;
  sourceSystem: string;
  accountId: string;
  alreadyRetained: boolean;
  newTransactions: number;
  revisions: number;
  /** Higher source revisions of unchanged content: recorded, but not corrections. */
  acknowledgedRevisions: number;
  /** Retained transactions this stage recorded as cancelled by the source. */
  cancelled: number;
  unchanged: number;
  excluded: number;
  headHash: string;
  registerEntries: number;
  retainedBy: string;
  retainedAtUtc: string;
}

export type AccountActivityRetentionState = "Open" | "NothingToRetain" | "Blocked" | "Outdated" | "Retained";

export interface AccountActivityStageRetention {
  stageId: string;
  state: AccountActivityRetentionState;
  detail: string;
  registerEntries: number;
  receipt: AccountActivityRetentionReceipt | null;
}

export type RollForwardLineStatus = "Matched" | "Break" | "NotComparable";

export interface AccountActivityRollForwardReport {
  openingLabel: string;
  activityLabel: string;
  closingLabel: string;
  accountId: string;
  openingAsOf: string;
  closingAsOf: string;
  cashDateBasis: ActivityCashDateBasis;
  status: HoldingsReconciliationStatus;
  activityRowsInWindow: number;
  activityRowsOutsideWindow: number;
  instruments: {
    instrumentKey: string; opening: number; activityDelta: number; expectedClosing: number;
    actualClosing: number | null; difference: number | null; status: RollForwardLineStatus; sourceKeys?: string[]; note?: string;
  }[];
  cash: {
    currency: string; opening: number | null; activityNet: number; activityRows: number; expectedClosing: number | null;
    actualClosing: number | null; difference: number | null; status: RollForwardLineStatus; note: string | null;
  }[];
  notes: string[];
  historyClaim: string;
  identities: ExchangeIdentityLine[];
  /** Corporate actions in the window that state a ratio, checked against the units held before them. */
  corporateActions: {
    instrumentKey: string; sourceTransactionId: string; tradeDate: string; unitsBefore: number; splitFrom: number; splitTo: number;
    statedChange: number; ratioChange: number | null; status: RollForwardLineStatus; note: string | null;
  }[];
}

/** The most the server lists in one call. */
export const RETAINED_STAGE_LIST_LIMIT = 100;

const evidenceRead = { allowDevelopmentFallback: false } as const;

export function listAccountActivityProfiles(options: ApiRequestOptions = {}) {
  return apiGetJson<AccountActivityProfileList>(activityExchangeProfilesEndpoint(), { ...options, ...evidenceRead });
}

export function saveAccountActivityProfile(profile: AccountActivityProfile, options: ApiRequestOptions = {}) {
  return apiPutJson<AccountActivityProfileRecord>(activityExchangeProfileEndpoint(profile.profileId), profile, options);
}

export function listAccountActivityStages(options: ApiRequestOptions = {}) {
  return apiGetJson<RetainedStageList<AccountActivityStageSummary>>(activityExchangeStagesEndpoint(), { ...options, ...evidenceRead });
}

/** Staged holdings snapshots: the opening and closing populations a roll-forward compares. */
export function listHoldingsMigrationStages(limit?: number, options: ApiRequestOptions = {}) {
  return apiGetJson<RetainedStageList<HoldingsStageSummary>>(holdingsMigrationStagesEndpoint(limit), { ...options, ...evidenceRead });
}

export function stageAccountActivityFile(profileId: string, file: File, options: ApiRequestOptions = {}) {
  return apiPostFileBody<AccountActivityStage>(activityExchangeStageUploadEndpoint(profileId, file.name), file, options);
}

export function getAccountActivityStage(stageId: string, options: ApiRequestOptions = {}) {
  return apiGetJson<AccountActivityStage>(activityExchangeStageEndpoint(stageId), { ...options, ...evidenceRead });
}

export function getAccountActivityRetention(stageId: string, options: ApiRequestOptions = {}) {
  return apiGetJson<AccountActivityStageRetention>(activityExchangeStageRetentionEndpoint(stageId), { ...options, ...evidenceRead });
}

export interface AccountActivityRetainCommand {
  expectedStageHash: string;
  retainWithExclusions: boolean;
  /** Transactions from the stage's notInFile list to record as cancelled by the source. */
  cancelTransactionIds?: string[];
  cancellationReason?: string;
}

/** Appends exactly the previewed new transactions, corrections and named cancellations. Retrying a retained stage appends nothing. */
export function retainAccountActivityStage(
  stageId: string, request: AccountActivityRetainCommand, options: ApiRequestOptions = {}
) {
  return apiPostJson<AccountActivityRetentionReceipt>(activityExchangeStageRetainEndpoint(stageId), request, options);
}

export function downloadAccountActivityStage(stageId: string, kind: ActivityStageExport, options: ApiRequestOptions = {}) {
  return apiGetBlob(activityExchangeStageExportEndpoint(stageId, kind), options);
}

export function downloadAccountActivityRegister(sourceSystem: string, accountId: string, format: "csv" | "xlsx", options: ApiRequestOptions = {}) {
  return apiGetBlob(activityExchangeRegisterExportEndpoint(sourceSystem, accountId, format), options);
}

/** Evaluates one measured row against a fund's posting rules. Read-only: it creates no journal. */
export function previewAccountActivityJournal(
  stageId: string, rowNumber: number, query: { fundProfileId: string; ledgerBookId?: string | null }, options: ApiRequestOptions = {}
) {
  return apiPostJson<ActivityJournalPreview>(activityExchangeJournalPreviewEndpoint(stageId, rowNumber, query), undefined, options);
}

export interface ActivityDraftRequest {
  sourceSystem: string;
  accountId: string;
  fundProfileId: string;
  ledgerBookId: string;
  entityId: string;
  accountingBasis: AccountingBasisKind;
  dateBasis: ActivityCashDateBasis;
  identityBasis: ExchangeIdentityBasis;
  /** Chart path for each accounting role the journals use. */
  accountPaths: Record<string, string>;
  from: string | null;
  to: string | null;
}

export type ActivityDraftState = "New" | "AlreadyDrafted" | "Correction" | "Invalid" | "Held";

export interface ActivityDraftRow {
  sourceTransactionId: string;
  sourceRevision: number;
  accountingDate: string | null;
  currency: string;
  netCashAmount: number | null;
  instrumentId: string | null;
  securityId: string | null;
  corporateActionId: string | null;
  state: ActivityDraftState;
  findings: { code: string; message: string }[];
}

/** Every retained observation, by where it ended up. Cash is inflow-positive. */
export interface ActivityDraftControl {
  observations: number;
  superseded: number;
  cancelled: number;
  outsideWindow: number;
  held: number;
  new: number;
  alreadyDrafted: number;
  correction: number;
  invalid: number;
  unaccounted: number;
  excluded: number;
  isBalanced: boolean;
  currencies: {
    currency: string; effective: number; outsideWindow: number; held: number; new: number; alreadyDrafted: number; correction: number; invalid: number; unaccounted: number;
  }[];
}

export interface ActivityDraftPreview {
  fingerprint: string;
  control: ActivityDraftControl;
  rows: ActivityDraftRow[];
  draftsToReview: { sourceTransactionId: string; journalEntryId: string; draftStatus: string; reason: string }[];
  unmappedAccounts: string[];
  exclusionsCsv: string;
}

/** Proposes one journal per retained transaction. Read-only. */
export function previewActivityJournalDrafts(request: ActivityDraftRequest, options: ApiRequestOptions = {}) {
  return apiPostJson<ActivityDraftPreview>(activityExchangeDraftsPreviewEndpoint(), request, options);
}

/** Creates the drafts of exactly the reviewed preview. They still need approval; nothing is posted. */
export function acceptActivityJournalDrafts(
  command: { preview: ActivityDraftRequest; expectedFingerprint: string; acceptExclusions: boolean }, options: ApiRequestOptions = {}
) {
  return apiPostJson<{ fingerprint: string; control: ActivityDraftControl; drafts: { createdDrafts: { externalJournalId: string }[] } }>(
    activityExchangeDraftsAcceptEndpoint(), command, options);
}

export function rollForwardAccountActivity(
  query: { openingStageId: string; closingStageId: string; cashDateBasis: ActivityCashDateBasis; identityBasis?: ExchangeIdentityBasis } & RollForwardActivitySource,
  options: ApiRequestOptions = {}
) {
  return apiGetJson<AccountActivityRollForwardReport>(activityExchangeRollForwardEndpoint(query), { ...options, ...evidenceRead });
}
