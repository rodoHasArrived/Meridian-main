/**
 * Pure presentation for Portfolio → Holdings migration. Every figure here is read from a retained
 * server record (profile, stage, run, reconciliation); a value the server marks unknown renders as
 * "Unknown", never as zero.
 */
import { isApiError } from "@/lib/api-errors";
import { formatAmountWithCode, formatCount, formatNumber, formatQuantity, formatTimestamp, formatUtcDate, VALUE_STATE_LABELS } from "@/lib/format";
import {
  CANONICAL_HOLDINGS_PROFILE_ID,
  HOLDINGS_MIGRATION_MAX_SOURCE_BYTES,
  type ExchangeIdentityBasis,
  type ExchangeIdentityLine,
  type HoldingsDiagnostic,
  type HoldingsMigrationAcceptRequest,
  type HoldingsMigrationProfileRecord,
  type HoldingsMigrationStage,
  type HoldingsReconciliationReport,
  type PortfolioImportRun
} from "@/lib/api/holdings-migration.api";

export const UNKNOWN_LABEL = "Unknown";

// ---------------------------------------------------------------------------------------------
// Errors

export type HoldingsMigrationErrorKind = "forbidden" | "validation" | "conflict" | "notFound" | "unavailable";

export interface HoldingsMigrationErrorView {
  kind: HoldingsMigrationErrorKind;
  title: string;
  detail: string;
  tone: "danger" | "warning";
}

export type HoldingsMigrationAction = "profile" | "stage" | "loadStage" | "accept" | "run" | "reconcile" | "download";

const NOT_FOUND_TITLES: Record<HoldingsMigrationAction, string> = {
  profile: "Mapping profile not found",
  stage: "Mapping profile or stage not found",
  loadStage: "Stage not found",
  accept: "Stage not found",
  run: "Import run not found",
  reconcile: "Reconciliation subject not found",
  download: "Export not found"
};

const ACTION_NOUNS: Record<HoldingsMigrationAction, string> = {
  profile: "load the mapping profile",
  stage: "stage the holdings file",
  loadStage: "load the stage",
  accept: "accept the stage",
  run: "load the import run",
  reconcile: "reconcile the holdings",
  download: "download the export"
};

/** Maps a failed call to an explicit state. Server problem detail is shown verbatim. */
export function describeHoldingsMigrationError(error: unknown, action: HoldingsMigrationAction): HoldingsMigrationErrorView {
  const serverDetail = isApiError(error) ? error.detail ?? error.message : error instanceof Error ? error.message : "";
  if (isApiError(error)) {
    switch (error.status) {
      case 401:
      case 403:
        return {
          kind: "forbidden",
          title: "Permission required",
          detail: `You cannot ${ACTION_NOUNS[action]}. Holdings migration requires the Admin maintenance or Manage fund structure permission, a resolved tenant scope${action === "accept" ? ", and a human operator session" : ""}.`,
          tone: "danger"
        };
      case 404:
        return { kind: "notFound", title: NOT_FOUND_TITLES[action], detail: serverDetail || "The server has no retained record with that id in this scope.", tone: "warning" };
      case 400:
      case 413:
      case 422:
        return { kind: "validation", title: action === "stage" ? "The file or request was rejected" : "The request was rejected", detail: serverDetail, tone: "danger" };
      case 409:
        return { kind: "conflict", title: "Conflict with the retained record", detail: serverDetail, tone: "warning" };
      default:
        break;
    }
  }
  return {
    kind: "unavailable",
    title: `Could not ${ACTION_NOUNS[action]}`,
    detail: serverDetail || "The service did not respond. Try again.",
    tone: "danger"
  };
}

// ---------------------------------------------------------------------------------------------
// Inputs

const PROFILE_ID_PATTERN = /^[a-z0-9-]{1,64}$/;
const GUID_PATTERN = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const EMPTY_GUID = "00000000-0000-0000-0000-000000000000";

export function validateProfileId(value: string): string | null {
  const trimmed = value.trim();
  if (!trimmed) return "Enter a mapping profile id.";
  if (trimmed === CANONICAL_HOLDINGS_PROFILE_ID || PROFILE_ID_PATTERN.test(trimmed)) return null;
  return "Profile ids are 1-64 lowercase letters, digits or hyphens.";
}

export function validateHoldingsFile(file: { name: string; size: number } | null): string | null {
  if (!file) return "Choose a holdings file to stage.";
  if (file.size === 0) return "The selected file is empty.";
  if (file.size > HOLDINGS_MIGRATION_MAX_SOURCE_BYTES) {
    return `Holdings files are limited to ${formatNumber(HOLDINGS_MIGRATION_MAX_SOURCE_BYTES, { maximumFractionDigits: 0 })} bytes.`;
  }
  return null;
}

export function isGuid(value: string): boolean {
  const trimmed = value.trim();
  return GUID_PATTERN.test(trimmed) && trimmed !== EMPTY_GUID;
}

export interface HoldingsAcceptForm {
  financialAccountId: string;
  ledgerBookId: string;
  periodId: string;
  prepareOpeningBalances: boolean;
}

export const EMPTY_HOLDINGS_ACCEPT_FORM: HoldingsAcceptForm = {
  financialAccountId: "",
  ledgerBookId: "",
  periodId: "",
  prepareOpeningBalances: false
};

export type HoldingsAcceptFormErrors = Partial<Record<"financialAccountId" | "ledgerBookId" | "periodId" | "prepareOpeningBalances", string>>;

export function validateAcceptForm(form: HoldingsAcceptForm, stage: HoldingsMigrationStage): HoldingsAcceptFormErrors {
  const errors: HoldingsAcceptFormErrors = {};
  if (!isGuid(form.financialAccountId)) errors.financialAccountId = "Enter the financial account id (a GUID).";
  if (!isGuid(form.ledgerBookId)) errors.ledgerBookId = "Enter the ledger book id (a GUID).";
  if (!isGuid(form.periodId)) errors.periodId = "Enter the accounting period id (a GUID).";
  if (form.prepareOpeningBalances && stage.openingBalanceBlockers.length > 0) {
    errors.prepareOpeningBalances = "This stage cannot prepare opening balances; resolve the listed blockers or accept without them.";
  }
  return errors;
}

/** The accept command for exactly the reviewed stage hash. `runId` is generated once per confirmation. */
export function buildAcceptRequest(form: HoldingsAcceptForm, stage: HoldingsMigrationStage, runId: string): HoldingsMigrationAcceptRequest {
  return {
    runId,
    expectedStageHash: stage.stageHash,
    financialAccountId: form.financialAccountId.trim(),
    ledgerBookId: form.ledgerBookId.trim(),
    periodId: form.periodId.trim(),
    prepareOpeningBalances: form.prepareOpeningBalances,
    subscribeTrades: false,
    subscribeDepth: false,
    createWatchlist: false
  };
}

export type ReconciliationDestinationKind = "stage" | "run";

export function validateReconciliationDestination(kind: ReconciliationDestinationKind, value: string, sourceStageId: string): string | null {
  const trimmed = value.trim();
  if (!trimmed) return kind === "run" ? "Enter the destination import run id." : "Enter the destination stage id.";
  if (kind === "run" && !isGuid(trimmed)) return "Import run ids are GUIDs.";
  if (kind === "stage" && trimmed === sourceStageId) return "Choose a different stage than the source.";
  return null;
}

// ---------------------------------------------------------------------------------------------
// URL state: only identifiers are restored, and restoring only reads. Acceptance is never replayed.

export interface HoldingsMigrationUrlState {
  profileId: string | null;
  stageId: string | null;
  runId: string | null;
}

export function readHoldingsMigrationUrlState(search: URLSearchParams): HoldingsMigrationUrlState {
  const read = (key: string) => search.get(key)?.trim() || null;
  const runId = read("runId");
  return { profileId: read("profileId"), stageId: read("stageId"), runId: runId && isGuid(runId) ? runId : null };
}

export function writeHoldingsMigrationUrlState(search: URLSearchParams, state: Partial<HoldingsMigrationUrlState>): URLSearchParams {
  const next = new URLSearchParams(search);
  for (const [key, value] of Object.entries(state)) {
    if (value) next.set(key, value); else next.delete(key);
  }
  return next;
}

// ---------------------------------------------------------------------------------------------
// Labels

/** A calendar DateOnly ("2026-03-31") as "Mar 31, 2026", without a time-zone shift. */
export function formatAsOfDate(value: string | null | undefined): string {
  if (!value) return UNKNOWN_LABEL;
  const match = /^(\d{4})-(\d{2})-(\d{2})/.exec(value);
  if (!match) return value;
  return formatUtcDate(new Date(Date.UTC(Number(match[1]), Number(match[2]) - 1, Number(match[3]))));
}

function shortHash(value: string | null | undefined): string {
  return value ? `${value.slice(0, 12)}…` : UNKNOWN_LABEL;
}

function amountLabel(value: number | null | undefined, currency: string): string {
  return formatAmountWithCode(value, currency, { maximumFractionDigits: 6, fallback: UNKNOWN_LABEL });
}

export interface HoldingsProfileView {
  profileId: string;
  sourceSystem: string;
  revisionLabel: string;
  savedByLabel: string;
  savedAtLabel: string;
  profileHashLabel: string;
  isCanonical: boolean;
  conventionsLabel: string;
  columns: { field: string; column: string }[];
  constants: { field: string; value: string }[];
}

export function buildProfileView(record: HoldingsMigrationProfileRecord): HoldingsProfileView {
  const profile = record.profile;
  return {
    profileId: profile.profileId,
    sourceSystem: profile.sourceSystem,
    revisionLabel: `Revision ${record.revision}`,
    savedByLabel: record.savedBy,
    savedAtLabel: formatTimestamp(record.savedAtUtc),
    profileHashLabel: shortHash(record.profileHash),
    isCanonical: profile.profileId === CANONICAL_HOLDINGS_PROFILE_ID,
    conventionsLabel: [
      `Dates ${profile.dateFormat ?? "yyyy-MM-dd"}`,
      `decimal ${profile.decimalConvention === "Comma" ? "comma" : "point"}`,
      profile.quantityConvention === "UnsignedWithSide" ? "unsigned quantity with side column" : "signed quantity",
      `delimiter "${profile.delimiter ?? ","}"`
    ].join(" · "),
    columns: Object.entries(profile.columns ?? {}).sort(([a], [b]) => a.localeCompare(b)).map(([field, column]) => ({ field, column })),
    constants: Object.entries(profile.constants ?? {}).sort(([a], [b]) => a.localeCompare(b)).map(([field, value]) => ({ field, value }))
  };
}

export interface HoldingsDiagnosticRow {
  id: string;
  rowLabel: string;
  fieldLabel: string;
  code: string;
  severity: HoldingsDiagnostic["severity"];
  severityStatus: "blocked" | "action";
  message: string;
}

export interface HoldingsCurrencyRow {
  id: string;
  currency: string;
  positionCountLabel: string;
  cashBalanceLabel: string;
  costBasisLabel: string;
  marketValueLabel: string;
}

export interface HoldingsInstrumentRow {
  id: string;
  instrumentLabel: string;
  identifierTypeLabel: string;
  currency: string;
  quantityLabel: string;
  quantitySort: number;
  costBasisLabel: string;
  marketValueLabel: string;
}

export interface HoldingsStageView {
  stageId: string;
  stageHashLabel: string;
  status: HoldingsMigrationStage["status"];
  statusLabel: string;
  sourceLabel: string;
  sourceFileName: string;
  sourceBytesLabel: string;
  profileLabel: string;
  accountLabel: string;
  asOfDateLabel: string;
  stagedByLabel: string;
  stagedAtLabel: string;
  historyClaimLabel: string;
  totalRows: number;
  acceptedRows: number;
  rejectedRows: number;
  duplicateRows: number;
  /** Rejected plus duplicate rows: the rows rejections.csv carries. */
  excludedRows: number;
  positionRecordsLabel: string;
  cashRecordsLabel: string;
  blockingCount: number;
  warningCount: number;
  diagnostics: HoldingsDiagnosticRow[];
  currencies: HoldingsCurrencyRow[];
  instruments: HoldingsInstrumentRow[];
  unmappedColumns: string[];
  openingBalanceBlockers: string[];
  canAccept: boolean;
  acceptBlockedReason: string | null;
}

export function buildStageView(stage: HoldingsMigrationStage): HoldingsStageView {
  const count = (disposition: string) => stage.rows.filter((row) => row.disposition === disposition).length;
  const acceptedRows = count("Accepted");
  const rejectedRows = count("Rejected");
  const duplicateRows = count("Duplicate");
  const blockingCount = stage.diagnostics.filter((d) => d.severity === "Blocking").length;
  const warningCount = stage.diagnostics.length - blockingCount;
  const acceptBlockedReason = stage.status !== "Ready"
    ? "The stage has blocking diagnostics. Correct the file and restage it; partial holdings populations are not accepted."
    : !stage.accountId || !stage.asOfDate
      ? "The stage has no single external account and as-of date."
      : null;

  return {
    stageId: stage.stageId,
    stageHashLabel: shortHash(stage.stageHash),
    status: stage.status,
    statusLabel: stage.status === "Ready" ? "Ready" : "Blocked",
    sourceLabel: stage.sourceSystem,
    sourceFileName: stage.sourceFileName,
    sourceBytesLabel: `${formatNumber(stage.sourceBytes, { maximumFractionDigits: 0 })} bytes`,
    profileLabel: `${stage.profileId} (revision ${stage.profileRevision})`,
    accountLabel: stage.accountId ?? UNKNOWN_LABEL,
    asOfDateLabel: formatAsOfDate(stage.asOfDate),
    stagedByLabel: stage.stagedBy,
    stagedAtLabel: formatTimestamp(stage.stagedAtUtc),
    historyClaimLabel: stage.historyClaim === "OpeningStateOnly"
      ? "Opening state only: the file carries no transaction, lot or cost history."
      : stage.historyClaim,
    totalRows: stage.rows.length,
    acceptedRows,
    rejectedRows,
    duplicateRows,
    excludedRows: rejectedRows + duplicateRows,
    positionRecordsLabel: formatCount(stage.controlTotals.positionRecords),
    cashRecordsLabel: formatCount(stage.controlTotals.cashRecords),
    blockingCount,
    warningCount,
    diagnostics: stage.diagnostics.map((d, index) => ({
      id: `${index}:${d.rowNumber ?? "file"}:${d.code}`,
      rowLabel: d.rowNumber === null ? "File" : `Row ${d.rowNumber}`,
      fieldLabel: d.field ?? VALUE_STATE_LABELS.notApplicable,
      code: d.code,
      severity: d.severity,
      severityStatus: d.severity === "Blocking" ? "blocked" : "action",
      message: d.message
    })),
    currencies: stage.controlTotals.currencies.map((c) => ({
      id: c.currency,
      currency: c.currency,
      positionCountLabel: formatCount(c.positionRecords),
      cashBalanceLabel: c.cashRecords > 0 ? amountLabel(c.cashBalance, c.currency) : "No cash row in file",
      costBasisLabel: knownTotalLabel(c.knownCostBasisTotal, c.unknownCostBasisCount, c.positionRecords, c.currency),
      marketValueLabel: knownTotalLabel(c.knownMarketValueTotal, c.unknownMarketValueCount, c.positionRecords, c.currency)
    })),
    instruments: stage.controlTotals.instruments.map((i) => ({
      id: i.instrumentKey,
      instrumentLabel: i.instrumentId,
      identifierTypeLabel: i.instrumentIdType,
      currency: i.currency,
      quantityLabel: formatQuantity(i.quantity, { maxDecimals: 8 }),
      quantitySort: i.quantity,
      costBasisLabel: amountLabel(i.costBasisTotal, i.currency),
      marketValueLabel: amountLabel(i.marketValue, i.currency)
    })),
    unmappedColumns: stage.unmappedColumns,
    openingBalanceBlockers: stage.openingBalanceBlockers,
    canAccept: acceptBlockedReason === null,
    acceptBlockedReason
  };
}

/** A known-value total is shown with the count of positions it excludes, never as a complete total. */
function knownTotalLabel(knownTotal: number, unknownCount: number, positions: number, currency: string): string {
  if (positions === 0) return VALUE_STATE_LABELS.notApplicable;
  if (unknownCount >= positions) return UNKNOWN_LABEL;
  const total = amountLabel(knownTotal, currency);
  return unknownCount > 0 ? `${total} known (${unknownCount} unknown)` : total;
}

export interface HoldingsRunView {
  runId: string;
  status: PortfolioImportRun["status"];
  statusLabel: string;
  startedAtLabel: string;
  updatedAtLabel: string;
  effectiveDateLabel: string;
  openingBalancesLabel: string;
  openingJournalEntryId: string | null;
  error: string | null;
  plannedSymbolsLabel: string;
  stageId: string | null;
}

export function buildRunView(run: PortfolioImportRun): HoldingsRunView {
  const requestedOpening = run.request.prepareOpeningBalances;
  return {
    runId: run.request.runId,
    status: run.status,
    statusLabel: run.status,
    startedAtLabel: formatTimestamp(run.startedAtUtc),
    updatedAtLabel: formatTimestamp(run.updatedAtUtc),
    effectiveDateLabel: formatAsOfDate(run.request.scope.effectiveDate),
    openingBalancesLabel: !requestedOpening
      ? "Not requested"
      : run.openingJournalEntryId
        ? "Draft queued for human approval; it is not posted until approved."
        : run.status === "Succeeded"
          ? "Requested; no draft id was retained."
          : "Requested; not yet queued.",
    openingJournalEntryId: run.openingJournalEntryId ?? null,
    error: run.error ?? null,
    plannedSymbolsLabel: run.plannedSymbols && run.plannedSymbols.length > 0 ? run.plannedSymbols.join(", ") : "None",
    stageId: run.request.fileSource?.stageId ?? null
  };
}

export interface HoldingsQuantityBreakRow {
  id: string;
  instrumentKey: string;
  sourceLabel: string;
  destinationLabel: string;
  differenceLabel: string;
  note: string;
}

export interface HoldingsMonetaryBreakRow {
  id: string;
  currency: string;
  measure: string;
  sourceLabel: string;
  destinationLabel: string;
  differenceLabel: string;
  note: string;
}

export interface HoldingsReconciliationView {
  status: HoldingsReconciliationReport["status"];
  statusLabel: string;
  sourceLabel: string;
  destinationLabel: string;
  sourceAsOfLabel: string;
  destinationAsOfLabel: string;
  recordCountsLabel: string;
  matchedInstrumentsLabel: string;
  quantityBreaks: HoldingsQuantityBreakRow[];
  monetaryBreaks: HoldingsMonetaryBreakRow[];
  notes: string[];
  identities: ExchangeIdentityRow[];
}

/** The operator's choices for matching instruments between files, in order of how much they assume. */
export const IDENTITY_BASIS_LABELS: Record<ExchangeIdentityBasis, string> = {
  SourceIdentifiers: "The same identifier in both files",
  SecurityMasterAsOf: "Security Master, on each date",
  SecurityMasterAsOfOrCurrent: "Security Master, or today's record if none"
};

const IDENTITY_STATUS = {
  Resolved: { label: "Matched on the date", severity: "ready" },
  AssumedFromCurrentRecord: { label: "Assumed from today's record", severity: "action" },
  Ambiguous: { label: "Several securities claim it", severity: "action" },
  NotFound: { label: "Not in the Security Master", severity: "action" },
  Unsupported: { label: "Type cannot be matched", severity: "info" }
} as const;

export interface ExchangeIdentityRow {
  id: string;
  identifierLabel: string;
  datesLabel: string;
  securityLabel: string;
  status: (typeof IDENTITY_STATUS)[ExchangeIdentityLine["status"]];
}

export function buildIdentityRows(identities: readonly ExchangeIdentityLine[]): ExchangeIdentityRow[] {
  return identities.map((line) => ({
    id: `${line.identifierType}:${line.identifier}:${line.status}:${line.securityId ?? ""}`,
    identifierLabel: `${line.identifierType} ${line.identifier}`,
    datesLabel: line.firstDate === line.lastDate ? formatAsOfDate(line.firstDate) : `${formatAsOfDate(line.firstDate)} to ${formatAsOfDate(line.lastDate)}`,
    securityLabel: line.securityId ?? (line.candidateSecurityIds.length > 0 ? line.candidateSecurityIds.join(", ") : VALUE_STATE_LABELS.notApplicable),
    status: IDENTITY_STATUS[line.status]
  }));
}

/** A line's own identifiers when the server matched several to one security; otherwise its key. */
export function instrumentLineLabel(line: { instrumentKey: string; sourceKeys?: string[] }): string {
  return line.sourceKeys?.length ? line.sourceKeys.join(", ") : line.instrumentKey;
}

const RECONCILIATION_STATUS_LABELS: Record<HoldingsReconciliationReport["status"], string> = {
  Reconciled: "Reconciled",
  Breaks: "Breaks detected",
  NotComparable: "Not comparable"
};

export function buildReconciliationView(report: HoldingsReconciliationReport): HoldingsReconciliationView {
  const quantity = (value: number | null) => value === null ? "Absent" : formatQuantity(value, { maxDecimals: 8 });
  return {
    status: report.status,
    statusLabel: RECONCILIATION_STATUS_LABELS[report.status] ?? report.status,
    sourceLabel: report.sourceLabel,
    destinationLabel: report.destinationLabel,
    sourceAsOfLabel: formatAsOfDate(report.sourceAsOfDate),
    destinationAsOfLabel: formatAsOfDate(report.destinationAsOfDate),
    recordCountsLabel: report.recordCountsMatch ? "Record counts match" : "Record counts differ",
    matchedInstrumentsLabel: formatCount(report.matchedInstruments),
    quantityBreaks: report.quantityBreaks.map((b) => ({
      id: b.instrumentKey,
      instrumentKey: instrumentLineLabel(b),
      note: b.note ?? "",
      sourceLabel: quantity(b.sourceQuantity),
      destinationLabel: quantity(b.destinationQuantity),
      differenceLabel: b.difference === null ? "Not computed" : formatQuantity(b.difference, { maxDecimals: 8, signed: true })
    })),
    monetaryBreaks: report.monetaryBreaks.map((b, index) => ({
      id: `${b.currency}:${b.measure}:${index}`,
      currency: b.currency,
      measure: b.measure,
      sourceLabel: amountLabel(b.source, b.currency),
      destinationLabel: amountLabel(b.destination, b.currency),
      differenceLabel: b.difference === null ? "Not computed" : formatAmountWithCode(b.difference, b.currency, { maximumFractionDigits: 6, signed: true }),
      note: b.note
    })),
    notes: report.notes,
    identities: buildIdentityRows(report.identities)
  };
}
