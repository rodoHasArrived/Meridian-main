import { apiGetJson, apiPostJson } from "@/lib/api/http-client";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";

export interface StatementScope {
  fundProfileId: string;
  ledgerBookId: string;
  fundAccountId: string;
  entityId: string;
  periodId: string;
}
export const treatments = {
  CashInterest: "Interest credited",
  Commission: "Commission paid",
  WithholdingTax: "Withholding tax paid",
  DividendDeclaration: "Dividend declaration",
  DividendReceipt: "Dividend receipt",
  InternalTransfer: "Internal transfer",
  BorrowFee: "Stock borrow fee",
  PaymentInLieu: "Payment in lieu"
} as const;
export type Treatment = keyof typeof treatments;
export interface RuleDefinition {
  institution: string;
  transactionType: string;
  description: string;
  prefix: boolean;
  currency: string;
  inflow: boolean;
  treatment: Treatment;
  priority: number;
  effectiveFrom: string;
  effectiveThrough?: string | null;
  securityId?: string | null;
  policyId?: string | null;
}
export interface AccountingRule {
  ruleId: string;
  revision: number;
  state: "Draft" | "Approved" | "Superseded" | "Retired";
  author: string;
  reason: string;
  evidenceId: string;
  definition: RuleDefinition;
  approval?: { promotedBy: string; promotedAtUtc: string; replay: { correct: number; matches: number } } | null;
  retiredFrom?: string | null;
}
export interface StatementSelection {
  economicId: string;
  revisionId: string;
  fingerprint: string;
}
export interface StatementDuplicate {
  economicId: string;
  institution: string;
  runId: string;
  batchId?: string | null;
  externalTransactionId?: string | null;
  date: string;
  description?: string | null;
  status: string;
}
/** Verified posting evidence. Decimal strings preserve the exact approved values. */
export interface StatementTradeReview {
  sale: boolean;
  fromOrder: boolean;
  selfAttested: boolean;
  quantity: string;
  unitPrice: string;
  fees?: string | null;
  settlementDate?: string | null;
  netCash: string;
  reliefMethod?: string | null;
  policyRevision?: string | null;
  basis: string;
  netGain?: string | null;
  reportedNetGain?: string | null;
  lots: Array<{ recordId: string; lotId: string; acquired: string; quantity: string; basis: string }>;
  journalIds: string[];
  batchIds: string[];
}
export interface StatementRow {
  isTrade?: boolean;
  canExclude?: boolean;
  trade?: StatementTradeReview | null;
  event: StatementSelection;
  institution: string;
  runId: string;
  batchId?: string | null;
  externalTransactionId?: string | null;
  date: string;
  amount: string;
  currency?: string | null;
  transactionType: string;
  description?: string | null;
  symbol: string;
  securityId?: string | null;
  status: string;
  treatment?: Treatment | null;
  explanation: string;
  journalEntryId?: string | null;
  journalStatus?: string | null;
  ruleId?: string | null;
  ruleRevision?: number | null;
  reviewer?: string | null;
  evidenceId?: string | null;
  /** The first matches from other imports. duplicateCount and duplicateFingerprint cover all of them. */
  duplicates?: StatementDuplicate[];
  duplicateCount?: number;
  duplicateFingerprint?: string | null;
}
export interface StatementWorkspace {
  scope: StatementScope;
  version: number;
  period: string;
  open: boolean;
  currency: string;
  policyId: string;
  policyVersion: string;
  includesLegacy: boolean;
  unenrolledFiles: number;
  coverageIssues: string[];
  actor: string;
  canManage: boolean;
  canApprove: boolean;
  rows: StatementRow[];
  rules: AccountingRule[];
  audit: Array<{
    commandId: string; at: string; actor: string; action: string; rationale: string; evidenceId: string;
    economicId?: string | null; revisionId?: string | null; ruleId?: string | null;
    ruleRevision?: number | null; journalEntryId?: string | null;
  }>;
}
export interface SimulationInput {
  definition?: RuleDefinition;
  ruleId?: string;
  events?: StatementSelection[];
}
export interface AccountingSimulation {
  version: number; scanned: number; matches: number; changed: number; conflicts: number; proposable: number;
  currency: string; debits: string; credits: string;
  promotion?: { canPromote: boolean; replay: { correct: number; matches: number }; reasons: string[] } | null;
  rows: Array<{
    economicId: string; priorStatus: string; status: string; treatment?: Treatment | null; explanation: string;
    changed: boolean; lines: { accountPath: string; accountId?: string | null; debit: string; credit: string }[];
  }>;
}
export interface AccountingIntent extends SimulationInput {
  action: "EnrollFiles" | "SaveRule" | "ApproveRule" | "RetireRule" | "Adjudicate" | "Reject" |
    "RequestExclusion" | "ApproveExclusion" | "Prepare" | "ConfirmSeparate";
  ruleRevision?: number;
  retireFrom?: string;
  treatment?: Treatment;
  counterpartyAccountId?: string;
  counterpartyEconomicId?: string;
  relatedJournalEntryId?: string;
  positionRunId?: string;
  duplicateFingerprint?: string;
  shortCarry?: {
    taxLotRecordId: string; lotId: string; accrualStart: string; accrualEnd: string;
    quantity: string; referencePrice?: string; annualRate?: string; daysPerYear?: number; amountPerUnit?: string;
  };
}
export interface AccountingCommand extends AccountingIntent {
  scope: StatementScope;
  commandId: string;
  expectedVersion: number;
  rationale: string;
  evidenceId: string;
}
export interface AccountingReceipt {
  commandId: string; version: number; replayed: boolean;
  outcomes: Array<{ economicId: string; journalEntryId?: string | null; status: string; message: string }>;
}

export function getStatementAccounting(scope: StatementScope, signal: AbortSignal) {
  const query = new URLSearchParams({ ...scope });
  return apiGetJson<StatementWorkspace>(UI_API_ROUTES.LedgerStatementAccounting + "?" + query,
    { signal, allowDevelopmentFallback: false, requireCompleteResponse: true });
}
export function simulateStatementAccounting(scope: StatementScope, input: SimulationInput, signal: AbortSignal) {
  return apiPostJson<AccountingSimulation>(UI_API_ROUTES.LedgerStatementAccountingSimulation,
    { ...input, scope }, { signal, allowDevelopmentFallback: false });
}
export function executeStatementAccounting(command: AccountingCommand, signal: AbortSignal) {
  return apiPostJson<AccountingReceipt>(UI_API_ROUTES.LedgerStatementAccountingCommands, command,
    { signal, allowDevelopmentFallback: false });
}
