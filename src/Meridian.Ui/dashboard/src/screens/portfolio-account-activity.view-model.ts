/**
 * Pure presentation for Portfolio → Account activity. Every figure is read from a retained server
 * record (profile, stage, register receipt) or from the server's roll-forward; a value the server
 * marks unknown renders as "Unknown", never as zero.
 */
import { isApiError } from "@/lib/api-errors";
import { formatAmountWithCode, formatCount, formatQuantity, formatTimestamp, pluralizeCount, VALUE_STATE_LABELS } from "@/lib/format";
import type {
  AccountActivityProfile,
  AccountActivityProfileRecord,
  AccountActivityRollForwardReport,
  AccountActivityStage,
  ActivityCashDateBasis,
  ActivityCashSign,
  ActivityDraftState,
  ActivityJournalPreview,
  ExchangeIdentityBasis,
  HoldingsStageSummary,
  StagedActivityRow
} from "@/lib/api/account-activity.api";
import { buildIdentityRows, formatAsOfDate, instrumentLineLabel, UNKNOWN_LABEL, type HoldingsMigrationErrorView } from "@/screens/portfolio-holdings-migration.view-model";

// ---------------------------------------------------------------------------------------------
// Errors

export type ActivityAction =
  | "profiles" | "saveProfile" | "stages" | "stage" | "loadStage" | "retention" | "retain" | "snapshots" | "rollForward" | "journal" | "draftPreview" | "draftAccept" | "download";

const ACTION_NOUNS: Record<ActivityAction, string> = {
  profiles: "load the mapping profiles",
  saveProfile: "save the mapping profile",
  stages: "list the staged files",
  stage: "stage the activity file",
  loadStage: "load the stage",
  retention: "read whether this stage is retained",
  retain: "retain the activity",
  snapshots: "list the holdings snapshots",
  rollForward: "roll the holdings forward",
  journal: "evaluate the posting rules",
  draftPreview: "preview the journal drafts",
  draftAccept: "create the journal drafts",
  download: "download the export"
};

/** Maps a failed call to an explicit state. The server's problem detail is shown verbatim. */
export function describeActivityError(error: unknown, action: ActivityAction): HoldingsMigrationErrorView {
  const detail = isApiError(error) ? error.detail ?? error.message : error instanceof Error ? error.message : "";
  const title = `Could not ${ACTION_NOUNS[action]}`;
  if (isApiError(error)) {
    if (error.status === 401 || error.status === 403) {
      return {
        kind: "forbidden",
        title: "Permission required",
        detail: action === "journal"
          ? "Evaluating posting rules also needs a ledger permission (Manage direct lending or Manage ledger reports) and access to the selected book's fund."
          : action === "draftPreview" || action === "draftAccept"
          ? "Drafting journals also needs a ledger permission (Manage direct lending or Manage ledger reports), access to the selected book's fund and a signed-in operator session."
          : `You cannot ${ACTION_NOUNS[action]}. Account activity requires the Admin maintenance or Manage fund structure permission and a resolved tenant and company scope${action === "retain" ? ", in a signed-in operator session" : ""}.`,
        tone: "danger"
      };
    }
    // A listing has no id to miss: 404 means the host does not serve the feature.
    if (error.status === 404 && (action === "profiles" || action === "stages" || action === "snapshots")) {
      return { kind: "notFound", title, detail: "This host does not offer file exchange. Update or reconfigure the host to use it.", tone: "warning" };
    }
    if (error.status === 404) return { kind: "notFound", title, detail: "There is no retained record with that id in this scope.", tone: "warning" };
    if (error.status === 409) return { kind: "conflict", title, detail, tone: "warning" };
    if (error.status === 400 || error.status === 413 || error.status === 422) return { kind: "validation", title, detail, tone: "danger" };
  }
  return { kind: "unavailable", title, detail: detail || "The service did not respond. Try again.", tone: "danger" };
}

// ---------------------------------------------------------------------------------------------
// Journal drafts

export interface ActivityDraftForm {
  ledgerBookId: string;
  entityId: string;
  /** Empty until stated; there is no default accounting date. */
  dateBasis: ActivityCashDateBasis | "";
  identityBasis: ExchangeIdentityBasis;
  from: string;
  to: string;
  accountPaths: Record<string, string>;
}

/** The server's accounting roles. A role that is left empty rejects only the journals that need it. */
export const ACTIVITY_DRAFT_ACCOUNTS: readonly { role: string; label: string; help?: string }[] = [
  { role: "cash", label: "Cash" },
  { role: "securities", label: "Securities at cost" },
  { role: "sale-proceeds-clearing", label: "Sale proceeds clearing", help: "Holds proceeds until the sold lots are relieved. The file states no cost." },
  { role: "trading-costs", label: "Trading costs", help: "Use the securities account to add commissions to cost, or an expense account to expense them." },
  { role: "dividend-income", label: "Dividend income" },
  { role: "interest-income", label: "Interest income" },
  { role: "income-charges", label: "Charges on income" },
  { role: "withholding-tax", label: "Withholding tax" },
  { role: "account-fees", label: "Account fees" },
  { role: "contributions", label: "Contributions" },
  { role: "withdrawals", label: "Withdrawals" },
  { role: "loan-principal", label: "Loan principal" },
  { role: "accrued-interest", label: "Accrued interest" }
];

export const DRAFT_STATE_LABELS: Record<ActivityDraftState, string> = {
  New: "New draft", AlreadyDrafted: "Already drafted", Correction: "Corrected since drafting", Invalid: "Cannot be drafted", Held: "Held"
};

export function draftRequestBlocker(form: ActivityDraftForm): string | null {
  if (!form.ledgerBookId) return "Choose a ledger book first.";
  if (!form.entityId.trim()) return "State the legal entity first.";
  if (!form.dateBasis) return "State the accounting date first.";
  if (form.from && form.to && form.from > form.to) return "The window ends before it starts.";
  return form.accountPaths.cash?.trim() ? null : "Name at least the cash account first.";
}

// ---------------------------------------------------------------------------------------------
// URL state: identifiers and read parameters only. Restoring re-reads; it never retains.

export interface ActivityUrlState {
  profileId: string | null;
  stageId: string | null;
  openingStageId: string | null;
  closingStageId: string | null;
  cashDateBasis: ActivityCashDateBasis | null;
  activitySource: "stage" | "register" | null;
  /** Null compares identifiers as the files write them. */
  identityBasis: Exclude<ExchangeIdentityBasis, "SourceIdentifiers"> | null;
}

export function readActivityUrlState(search: URLSearchParams): ActivityUrlState {
  const read = (key: string) => search.get(key)?.trim() || null;
  const basis = read("cashDateBasis");
  const source = read("activitySource");
  const identity = read("identityBasis");
  return {
    profileId: read("profileId"),
    stageId: read("stageId"),
    openingStageId: read("openingStageId"),
    closingStageId: read("closingStageId"),
    cashDateBasis: basis === "TradeDate" || basis === "SettlementDate" ? basis : null,
    activitySource: source === "stage" || source === "register" ? source : null,
    identityBasis: identity === "SecurityMasterAsOf" || identity === "SecurityMasterAsOfOrCurrent" ? identity : null
  };
}

export function writeActivityUrlState(search: URLSearchParams, state: Partial<ActivityUrlState>): URLSearchParams {
  const next = new URLSearchParams(search);
  for (const [key, value] of Object.entries(state)) {
    if (value) next.set(key, value); else next.delete(key);
  }
  return next;
}

// ---------------------------------------------------------------------------------------------
// Mapping profile editor

export interface ActivityFieldDefinition {
  field: string;
  label: string;
  /** The profile cannot be saved without it (mapped, or constant where that is allowed). */
  required?: boolean;
  /** The server accepts one value for the whole file. */
  constant?: boolean;
  measured?: boolean;
}

/** Contract fields a profile may map, in canonical column order. The server validates every mapping. */
export const ACTIVITY_FIELDS: readonly ActivityFieldDefinition[] = [
  { field: "activity_type", label: "Activity type", required: true },
  { field: "account_id", label: "Account", required: true, constant: true },
  { field: "trade_date", label: "Trade date", required: true },
  { field: "settlement_date", label: "Settlement date" },
  { field: "instrument_id_type", label: "Instrument identifier type", constant: true },
  { field: "instrument_id", label: "Instrument identifier" },
  { field: "quantity", label: "Quantity" },
  { field: "price", label: "Price" },
  { field: "gross_amount", label: "Gross amount" },
  { field: "fees", label: "Fees" },
  { field: "net_cash_amount", label: "Net cash amount" },
  { field: "currency", label: "Currency", required: true, constant: true },
  { field: "source_transaction_id", label: "Source transaction id", required: true },
  { field: "source_revision", label: "Source revision" },
  { field: "schema_version", label: "Schema version" },
  { field: "split_from", label: "Split ratio: from" },
  { field: "split_to", label: "Split ratio: to" },
  { field: "principal", label: "Principal", measured: true },
  { field: "accrued_interest", label: "Accrued interest", measured: true },
  { field: "interest", label: "Interest income", measured: true },
  { field: "commission", label: "Commission", measured: true },
  { field: "withholding_tax", label: "Withholding tax", measured: true },
  { field: "other_fees", label: "Other fees", measured: true }
];

export const ACTIVITY_TYPE_CODES = [
  "buy", "sell", "dividend", "interest", "fee", "deposit", "withdrawal", "transfer_in", "transfer_out", "loan_repayment", "corporate_action"
] as const;

export const CASH_SIGN_LABELS: Record<ActivityCashSign, string> = {
  InflowPositive: "Positive is cash arriving in the account",
  OutflowPositive: "Positive is cash leaving the account",
  UnsignedByActivityType: "Amounts have no sign; the activity type gives the direction"
};

export interface ActivityProfileForm {
  profileId: string;
  sourceSystem: string;
  cashSign: ActivityCashSign | "";
  dateFormat: string;
  decimalConvention: "Point" | "Comma";
  delimiter: string;
  columns: Record<string, string>;
  constants: Record<string, string>;
  activityCodes: string;
}

export const EMPTY_ACTIVITY_PROFILE_FORM: ActivityProfileForm = {
  profileId: "", sourceSystem: "", cashSign: "", dateFormat: "yyyy-MM-dd", decimalConvention: "Point", delimiter: ",",
  columns: {}, constants: {}, activityCodes: ""
};

export function profileToForm(profile: AccountActivityProfile): ActivityProfileForm {
  return {
    profileId: profile.profileId,
    sourceSystem: profile.sourceSystem,
    cashSign: profile.cashSign ?? "",
    dateFormat: profile.dateFormat,
    decimalConvention: profile.decimalConvention,
    delimiter: profile.delimiter,
    columns: { ...profile.columns },
    constants: { ...profile.constants },
    activityCodes: Object.entries(profile.activityTypeValues ?? {}).map(([code, type]) => `${code} = ${type}`).join("\n")
  };
}

/**
 * The profile the form describes. Only the activity-code lines are parsed here, because the wire
 * shape cannot carry a malformed line; every other rule is the server's.
 */
export function formToProfile(form: ActivityProfileForm): { profile: AccountActivityProfile } | { error: string } {
  if (!form.profileId.trim()) return { error: "Enter a profile id." };
  const activityTypeValues: Record<string, string> = {};
  for (const line of form.activityCodes.split("\n")) {
    if (!line.trim()) continue;
    const separator = line.lastIndexOf("=");
    const code = line.slice(0, Math.max(separator, 0)).trim();
    const type = line.slice(separator + 1).trim();
    if (separator < 0 || !code || !type) return { error: `Write "${line.trim()}" as: source code = activity type.` };
    if (Object.hasOwn(activityTypeValues, code)) return { error: `Source code "${code}" is listed twice.` };
    activityTypeValues[code] = type;
  }
  const filled = (values: Record<string, string>) =>
    Object.fromEntries(Object.entries(values).map(([key, value]) => [key, value.trim()]).filter(([, value]) => value));
  return {
    profile: {
      profileId: form.profileId.trim(),
      sourceSystem: form.sourceSystem.trim(),
      cashSign: form.cashSign || null,
      dateFormat: form.dateFormat,
      decimalConvention: form.decimalConvention,
      delimiter: form.delimiter,
      columns: filled(form.columns),
      constants: filled(form.constants),
      activityTypeValues
    }
  };
}

/**
 * Column names from the first line of a delimited text file, offered as suggestions only: the server
 * reads the file itself and reports any mapped column it cannot find.
 */
export function suggestHeaders(text: string, delimiter: string): string[] {
  const line = text.replace(/^\uFEFF/, "").split(/\r?\n/, 1)[0] ?? "";
  const headers: string[] = [];
  let current = "";
  let quoted = false;
  for (const char of line) {
    if (char === '"') quoted = !quoted;
    else if (char === delimiter && !quoted) { headers.push(current); current = ""; }
    else current += char;
  }
  headers.push(current);
  return [...new Set(headers.map((header) => header.trim()).filter(Boolean))];
}

export function describeProfile(record: AccountActivityProfileRecord): string {
  const { profile } = record;
  return [
    `Dates ${profile.dateFormat}`,
    `decimal ${profile.decimalConvention === "Comma" ? "comma" : "point"}`,
    profile.cashSign ? CASH_SIGN_LABELS[profile.cashSign].toLowerCase() : "cash sign not stated"
  ].join(" · ");
}

// ---------------------------------------------------------------------------------------------
// Stage review

export interface ActivityRowView {
  id: string;
  rowNumber: number;
  resultLabel: string;
  typeLabel: string;
  tradeDateLabel: string;
  settlementDateLabel: string;
  instrumentLabel: string;
  quantityLabel: string;
  grossLabel: string;
  feesLabel: string;
  netCashLabel: string;
  netCashSort: number | null;
  transactionLabel: string;
}

const TYPE_LABELS: Record<NonNullable<StagedActivityRow["activityType"]>, string> = {
  Buy: "Buy", Sell: "Sell", Dividend: "Dividend", Interest: "Interest", Fee: "Fee", Deposit: "Deposit", Withdrawal: "Withdrawal",
  TransferIn: "Transfer in", TransferOut: "Transfer out", LoanRepayment: "Loan repayment", CorporateAction: "Corporate action"
};

const CLASSIFICATION_LABELS: Record<NonNullable<StagedActivityRow["classification"]>, string> = {
  New: "New",
  Unchanged: "Unchanged",
  Revision: "Correction",
  Conflict: "Conflict: identity reused",
  Stale: "Stale: older revision",
  Cancelled: "Retained as cancelled"
};

// Lines are compared at zero tolerance, so a tiny difference must stay visible instead of rounding to zero.
function amount(value: number | null | undefined, currency: string | null, signed = false): string {
  if (value === null || value === undefined) return UNKNOWN_LABEL;
  return formatAmountWithCode(value, currency ?? "", { maximumFractionDigits: 12, signed, fallback: UNKNOWN_LABEL });
}

function quantity(value: number | null, signed = false): string {
  return value === null ? UNKNOWN_LABEL : formatQuantity(value, { maxDecimals: 12, signed });
}

export function isRetainable(row: StagedActivityRow): boolean {
  return row.disposition === "Accepted" && (row.classification === "New" || row.classification === "Revision"
    || (row.classification === "Unchanged" && Boolean(row.supersedesContentHash)));
}

function corporateActionUnits(row: StagedActivityRow): string {
  if (row.quantity === null) return VALUE_STATE_LABELS.notApplicable;
  const ratio = row.splitFrom && row.splitTo ? ` (${quantity(row.splitFrom)} to ${quantity(row.splitTo)})` : "";
  return `${quantity(row.quantity, true)}${ratio}`;
}

function buildRow(row: StagedActivityRow): ActivityRowView {
  const corporateAction = row.activityType === "CorporateAction";
  const movesUnits = corporateAction || row.activityType === "Buy" || row.activityType === "Sell" || row.activityType === "TransferIn" || row.activityType === "TransferOut";
  const transfer = row.activityType === "TransferIn" || row.activityType === "TransferOut";
  const cashOnly = row.activityType === "Deposit" || row.activityType === "Withdrawal";
  const applies = (value: string, relevant: boolean) => relevant || row.activityType === null ? value : VALUE_STATE_LABELS.notApplicable;
  return {
    id: String(row.rowNumber),
    rowNumber: row.rowNumber,
    resultLabel: row.disposition !== "Accepted" || !row.classification ? row.disposition : CLASSIFICATION_LABELS[row.classification],
    typeLabel: row.activityType ? TYPE_LABELS[row.activityType] : UNKNOWN_LABEL,
    tradeDateLabel: formatAsOfDate(row.tradeDate),
    settlementDateLabel: formatAsOfDate(row.settlementDate),
    instrumentLabel: row.instrumentId ? [row.instrumentIdType, row.instrumentId].filter(Boolean).join(" ") : applies(UNKNOWN_LABEL, movesUnits),
    quantityLabel: corporateAction ? corporateActionUnits(row) : applies(quantity(row.quantity), movesUnits),
    grossLabel: applies(amount(row.grossAmount, row.currency), !transfer && !cashOnly && !corporateAction),
    feesLabel: applies(amount(row.fees, row.currency), !transfer && !cashOnly && !corporateAction),
    // A corporate action that states no cash moved none; it is not a missing amount.
    netCashLabel: applies(amount(row.netCashAmount, row.currency, true), !transfer && !(corporateAction && row.netCashAmount === null)),
    netCashSort: row.netCashAmount,
    transactionLabel: row.sourceTransactionId ? `${row.sourceTransactionId} rev ${row.sourceRevision}` : UNKNOWN_LABEL
  };
}

export function buildActivityStageView(stage: AccountActivityStage) {
  const count = (predicate: (row: StagedActivityRow) => boolean) => stage.rows.filter(predicate).length;
  const classified = (kind: StagedActivityRow["classification"]) => count((row) => row.disposition === "Accepted" && row.classification === kind);
  const retainable = count(isRetainable);
  const acknowledged = count((row) => row.classification === "Unchanged" && isRetainable(row));
  const rejected = count((row) => row.disposition === "Rejected");
  const duplicates = count((row) => row.disposition === "Duplicate");
  const conflicts = classified("Conflict");
  const stale = classified("Stale");
  const cancelled = classified("Cancelled");
  return {
    statusLabel: stage.status === "Ready" ? "Ready" : stage.status === "Blocked" ? "Blocked" : "Ready with exclusions",
    severity: stage.status === "Ready" ? "ready" as const : stage.status === "Blocked" ? "blocked" as const : "action" as const,
    accountLabel: stage.accountId ?? UNKNOWN_LABEL,
    windowLabel: stage.firstTradeDate && stage.lastTradeDate
      ? `${formatAsOfDate(stage.firstTradeDate)} to ${formatAsOfDate(stage.lastTradeDate)}` : UNKNOWN_LABEL,
    stagedLabel: `${formatTimestamp(stage.stagedAtUtc)} by ${stage.stagedBy}`,
    newRows: classified("New"),
    corrections: classified("Revision"),
    /** Corrections that bring back a transaction the register holds as cancelled. */
    reinstated: stage.diagnostics.filter((d) => d.code === "ReinstatesCancelledActivity").length,
    /** Unchanged content under a higher source revision: retaining records the revision only. */
    acknowledged,
    unchanged: classified("Unchanged") - acknowledged,
    retainable,
    /** Rows rejections.csv carries: the operator must correct these at the source. */
    excluded: rejected + duplicates + conflicts + stale + cancelled,
    excludedLabel: `${rejected} rejected, ${duplicates} duplicate, ${conflicts} conflicting, ${stale} stale${cancelled > 0 ? `, ${cancelled} retained as cancelled` : ""}`,
    /** Retained earlier, dated inside this file's range, and absent from it. */
    notInFile: (stage.notInFile ?? []).map((item) => ({
      id: item.sourceTransactionId,
      tradeDateLabel: formatAsOfDate(item.tradeDate),
      typeLabel: TYPE_LABELS[item.activityType],
      instrumentLabel: item.instrumentId ? [item.instrumentIdType, item.instrumentId].filter(Boolean).join(" ") : VALUE_STATE_LABELS.notApplicable,
      quantityLabel: item.quantity === null ? VALUE_STATE_LABELS.notApplicable : quantity(item.quantity),
      netCashLabel: item.netCashAmount === null ? VALUE_STATE_LABELS.notApplicable : amount(item.netCashAmount, item.currency, true)
    })),
    diagnostics: stage.diagnostics.map((d, index) => ({
      id: `${index}:${d.code}`,
      rowLabel: d.rowNumber === null ? "File" : `Row ${d.rowNumber}`,
      fieldLabel: d.field ?? VALUE_STATE_LABELS.notApplicable,
      code: d.code,
      severity: d.severity,
      severityStatus: d.severity === "Blocking" ? "blocked" as const : "action" as const,
      message: d.message
    })),
    currencies: stage.controlTotals.currencies.map((c) => ({
      id: c.currency,
      currency: c.currency,
      rowsLabel: formatCount(c.cashRows),
      inflowsLabel: amount(c.inflows, c.currency),
      outflowsLabel: amount(c.outflows, c.currency),
      netCashLabel: amount(c.netCash, c.currency, true),
      feesLabel: c.unknownFeeRows > 0
        ? `${amount(c.knownFees, c.currency)} known (${pluralizeCount(c.unknownFeeRows, "row")} unknown)`
        : amount(c.knownFees, c.currency)
    })),
    rows: stage.rows.map(buildRow)
  };
}

// ---------------------------------------------------------------------------------------------
// Roll-forward

/** Ready snapshots of the activity's account, oldest first: the only populations a roll-forward accepts. */
export function eligibleSnapshots(snapshots: readonly HoldingsStageSummary[], accountId: string | null): HoldingsStageSummary[] {
  return snapshots.filter((s) => s.status === "Ready" && s.asOfDate && s.accountId === accountId)
    .sort((a, b) => a.asOfDate!.localeCompare(b.asOfDate!) || a.stagedAtUtc.localeCompare(b.stagedAtUtc));
}

export function snapshotLabel(snapshot: HoldingsStageSummary): string {
  return `${formatAsOfDate(snapshot.asOfDate)} · ${snapshot.sourceFileName} · ${snapshot.stageId.slice(0, 8)}`;
}

const LINE_STATUS = {
  Matched: { label: "Matched", severity: "ready" },
  Break: { label: "Break", severity: "action" },
  NotComparable: { label: "Not comparable", severity: "info" }
} as const;

const REPORT_STATUS = {
  Reconciled: { label: "Reconciled", severity: "ready" },
  Breaks: { label: "Breaks found", severity: "action" },
  NotComparable: { label: "Not comparable", severity: "info" }
} as const;

export function buildRollForwardView(report: AccountActivityRollForwardReport) {
  const lines = [...report.instruments, ...report.cash, ...report.corporateActions];
  const breaks = lines.filter((line) => line.status === "Break").length;
  const notComparable = lines.filter((line) => line.status === "NotComparable").length;
  return {
    status: REPORT_STATUS[report.status],
    identities: buildIdentityRows(report.identities),
    summary: report.status === "Reconciled"
      ? "The supplied activity explains every change between the two snapshots."
      : [
          breaks > 0 ? `${pluralizeCount(breaks, "line")} the supplied activity does not explain` : null,
          notComparable > 0 ? `${pluralizeCount(notComparable, "line")} that cannot be compared` : null
        ].filter(Boolean).join("; ") + ".",
    windowLabel: `After ${formatAsOfDate(report.openingAsOf)}, through ${formatAsOfDate(report.closingAsOf)}`,
    basisLabel: report.cashDateBasis === "TradeDate" ? "Trade date" : "Settlement date",
    rowsLabel: `${report.activityRowsInWindow} applied, ${report.activityRowsOutsideWindow} outside the window`,
    instruments: report.instruments.map((line) => ({
      id: line.instrumentKey,
      label: instrumentLineLabel(line),
      openingLabel: quantity(line.opening),
      activityLabel: quantity(line.activityDelta, true),
      expectedLabel: quantity(line.expectedClosing),
      actualLabel: quantity(line.actualClosing),
      differenceLabel: line.difference === null ? "Not computed" : quantity(line.difference, true),
      status: LINE_STATUS[line.status],
      note: line.note ?? ""
    })),
    corporateActions: report.corporateActions.map((line) => ({
      id: line.sourceTransactionId,
      transactionLabel: line.sourceTransactionId,
      dateLabel: formatAsOfDate(line.tradeDate),
      ratioLabel: `${quantity(line.splitFrom)} to ${quantity(line.splitTo)}`,
      beforeLabel: quantity(line.unitsBefore),
      ratioChangeLabel: line.ratioChange === null ? "Not computed" : quantity(line.ratioChange, true),
      statedChangeLabel: quantity(line.statedChange, true),
      status: LINE_STATUS[line.status],
      note: line.note ?? ""
    })),
    cash: report.cash.map((line) => ({
      id: line.currency,
      label: line.currency,
      openingLabel: amount(line.opening, line.currency),
      activityLabel: amount(line.activityNet, line.currency, true),
      expectedLabel: amount(line.expectedClosing, line.currency),
      actualLabel: amount(line.actualClosing, line.currency),
      differenceLabel: line.difference === null ? "Not computed" : amount(line.difference, line.currency, true),
      status: LINE_STATUS[line.status],
      note: line.note ?? ""
    }))
  };
}

// ---------------------------------------------------------------------------------------------
// Measured journal preview

export function measuredRows(stage: AccountActivityStage): (StagedActivityRow & { journalPreview: ActivityJournalPreview })[] {
  return stage.rows.filter((row): row is StagedActivityRow & { journalPreview: ActivityJournalPreview } => Boolean(row.journalPreview));
}

export function buildJournalView(preview: ActivityJournalPreview) {
  const currency = preview.cash.currency;
  return {
    title: preview.classification === "loan-repayment" ? "Loan repayment" : "Bond purchase",
    ruleId: preview.ruleId,
    reviewReason: preview.reviewReason,
    differenceLabel: preview.remainingCashDifference === null ? "Not computed" : amount(preview.remainingCashDifference, currency, true),
    lines: preview.journalLines.map((line) => ({
      id: line.lineId,
      accountPath: line.accountPath,
      debitLabel: line.side === "Debit" ? amount(line.amount, line.currency) : "",
      creditLabel: line.side === "Credit" ? amount(line.amount, line.currency) : "",
      sourceLabel: line.description ?? line.economicComponentId ?? VALUE_STATE_LABELS.notApplicable
    }))
  };
}

/** Why the fund's posting rules cannot be evaluated for this row; null when they can. Mirrors the server's own refusal. */
export function journalEvaluationBlocker(row: StagedActivityRow, retentionState: string | null): string | null {
  if (row.classification === "Unchanged") return "This transaction is already retained, so it cannot originate another journal.";
  if (row.classification === "Revision") return "A correction adjusts the original journal. Only a new transaction can originate one.";
  if (row.journalPreview?.reviewReason || !row.journalPreview?.journalLines.length) return "Resolve the review reason and restage first.";
  if (retentionState === "Retained") return "This stage is already retained. Posting rules can be evaluated only before retention.";
  if (retentionState === "Outdated") return "This preview is outdated. Restage the file first.";
  return null;
}
